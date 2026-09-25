Are the three parts novel?
1. One hub that makes several tools work together: not novel.

agentgateway (a Linux Foundation project) and IBM ContextForge v1.0 already put MCP, A2A and model routing behind one local proxy. Docker MCP Gateway, MetaMCP and 1MCP do per-client tool profiles and filtering.
IBM's ACP merged into A2A in August 2025. "ACP" now usually means Zed's Agent Client Protocol, which connects editors to agents, so the ACP-plus-A2A split in your plan is out of date.
Clients cap how many tools they accept (VS Code Copilot 128, Cursor about 40), so one shared endpoint with every tool won't work. Each client needs its own filtered profile.
Possible gap, medium-low confidence: a local agent handing work to Claude Code, Goose or Continue over A2A. Nobody found a product doing this, but nobody searched for it directly either.
2. Middleware around agent calls: not novel.

LangChain 1.x ships before_model, after_model and wrap_model_call/wrap_tool_call hooks, with about 19 built-in middlewares (summarization, PII, HITL, retry, fallback, call limits). Microsoft Agent Framework, Google ADK and Pydantic AI have equivalents.
LiteLLM and Kong do the same at the HTTP layer. Any client that lets you set its base URL, Claude Code included via ANTHROPIC_BASE_URL, gets one shared pipeline for model calls.
LLMLingua-2 compression is already a Kong plugin, but only in the enterprise edition. The evidence says it hurts coding agents because it strips formatting, and it adds an attack surface. I'd drop it.
Remaining gap: one pipeline for tool calls and agent lifecycle that works across frameworks. Real, but narrow.
3. Agent templates: partly novel (medium confidence).

None of the agent frameworks checked applies several partial configs in order with a merge rule per field. Claude Code's docs say outright that subagents have no extends mechanism. Continue.dev had the closest thing, and its repo is now read-only after Cursor acqui-hired the team.
Config tools already do this, and Nix does it best: numeric priorities, plus an error when two configs set the same field at equal priority.
Flaw in your current design: each template picks its own strategy for a field, so the result depends on the order templates are applied. Scalars like model and temperature also silently take the last value.
Fix: set the merge strategy once per field in the schema, and have templates carry only priority and order. Treat equal-priority conflicts on a scalar as an error. Build the prompt from named sections so a template can replace a section instead of appending text. Record which template set each field.
One non-peer-reviewed paper (arXiv 2606.26356) found that changing one prompt fragment shifts how the others behave. So evals have to run on the composed agent, not on each template alone.
Decisions queue and dashboard
No maintained, self-hostable product for "agent asks a multiple-choice question, human answers". LangChain Agent Inbox was archived 2026-09-20 and HumanLayer is deprecated.
A mature building block exists: MCP elicitation. Claude Code has supported it since v2.1.76, showing enum fields as dropdowns and booleans as checkboxes.
No tool tracks throughput over markdown work items. The vault dashboard plus a small queue you build stands.
Warnings
Name collision. Two live projects use the name. i-am-bee/agentstack (IBM/Linux Foundation, the renamed BeeAI Platform) does nearly the same job. AgentOps' AgentStack owns the agentstack package on PyPI and the CLI name.
Licenses. The LangGraph library is MIT, but its Agent Server is Elastic License 2.0 and self-hosted production needs an Enterprise key. Flowise has reached end of life. Dify, CrewAI Studio and Open WebUI all carry license limits.
Maintenance load. Running 10 or more services is heavy for one person. Langflow, the Tauri shell, and running Phoenix alongside Grafana are candidates to cut.
Recommendation: build on existing pieces, build only the gaps
Adopt: an existing gateway (agentgateway or ContextForge) instead of the FastMCP gateway, one observability backend, and MCP elicitation for human-in-the-loop questions.
Consider: Microsoft Agent Framework (MIT, 1.0 in April 2026, supports .NET and MCP, has a local debugging UI and approval gates) as the runtime instead of LangGraph. It fits your .NET background, and the LangGraph server license is a risk. Its A2A support was incomplete at 1.0 and I haven't rechecked it.
Build: the template composer with the Nix-style fix, the decisions queue, the work dashboard, and possibly the A2A bridge to coding agents.
Caveat: this assumes AgentStack is tooling for your own pipeline. If it's meant to be a product, the adopt-versus-build balance changes.
Two decisions are yours:

Rename AgentStack, given the two projects already using the name.
Move merge strategy from each template into the schema (I recommend it).

hmm, ok, so it sounds like we should use an agent gateway, which is best? why agent framework over langgraph? need langgraph for langflow. "Config tools already do this, and Nix does it best: numeric priorities, plus an error when two configs set the same field at equal priority." sounds like we need to use nix for this instead then? so could we define a kanban workflow that forces agents to go through a specific structure and minimize token use and goal drift through this redirection in tooling?
Which gateway
The researchers didn't benchmark these side by side, so this is medium confidence.

agentgateway	ContextForge
Stack	Rust, one binary, Linux Foundation project	Python, IBM, v1.0.x
Covers	MCP, A2A, LLM routing	MCP, A2A, REST and gRPC wrapped as MCP tools, admin UI, federation
Fit	Light and local-first, fewer features	Heavier, more features
Pick agentgateway unless you need REST APIs turned into MCP tools or an admin UI. Check Windows support before committing. I haven't verified it for either.

LangGraph vs Agent Framework
Langflow isn't built on LangGraph. It uses LangChain components and its own graph runtime, and it can expose flows as MCP tools. Needing Langflow doesn't force LangGraph (high-ish confidence).
I overstated the license risk. The ELv2 license and enterprise key only apply to LangGraph's hosted Agent Server. The MIT library behind your own FastAPI host, which is what AgentStack does, is fine.
AgentStack is already written in Python. Switching to Agent Framework means a rewrite, for the benefit of a .NET fit.
Revised: keep LangGraph. LangChain 1.x middleware already covers your middleware piece. Agent Framework only makes sense if you move AgentStack to .NET.
Nix
Don't use Nix itself. It runs on Windows only through WSL, and making it the agent-config engine means a heavy toolchain for one feature. Copy its merge rules instead:

Your own code: a priority-based merge plus a conflict error. Roughly 100 lines of Python, on top of the Pydantic models you likely already have.
CUE: a real option if you also want schema validation. Its merges don't depend on order, conflicting concrete values are an error by design, * marks defaults, and there's a native Windows binary (medium-high confidence).
Start with your own code, and move to CUE if you need schema validation.

Kanban workflow enforced by tools
Yes. This is the highest-value idea so far, worth more than the gateway. Make the workflow a state machine the tools enforce, instead of prompt instructions agents can drift from.

Build it as a pipeline MCP server over the vault. Agents get only these calls, never raw vault access:

claim_next(role) returns only work items in that role's entry state. It replaces the manual claim.ps1 step.
get_context(item, stage) returns only the slice that stage needs. A dev agent gets the task, its acceptance criteria and the relevant technical-direction section, not the whole note. For scale: WI-079 is 45 KB, roughly 11k tokens, read in full by every agent at every stage.
submit(item, stage_output) is checked against a schema for each stage, rejected if invalid, and then moves the item to the only legal next state. The DoR/DoD checks run there.
ask_decision(question, options) writes to the Decisions queue and parks the item as awaiting-human.
raise_flag(...) is the only exit from the current stage. It's the escape hatch that stops agents getting stuck.
Two things add enforcement on top:

A PreToolUse hook blocks edits to files outside the task's declared scope.
Transition timestamps go into frontmatter automatically, which gives the dashboard the completion dates it currently lacks.
Caveats:

This limits drift between stages, not inside one. A dev agent can still go off course while implementing; schemas, the file-scope hook and review catch it.
Too strict and agents stall, so raise_flag has to exist from day one.
The token savings are unmeasured. Record tokens per task before and after.
Prior art is partial. Backlog.md and Taskmaster have task MCP servers but don't gate transitions; LangGraph and Temporal are state machines without the kanban layer. Medium confidence that nothing combines slicing, gating and a decisions queue.
This doesn't need AgentStack. It can go into the current CodeAnalyzer vault pipeline now, and AgentStack can use the same server later.

Should I file this as a work item? The business-analyst agent would draft the use cases and acceptance criteria.


is langflow or agent framework preferable? I do most work in C#, but don't want to pick inferior tooling due to language
You're comparing two different kinds of tool:

Langflow is a visual flow builder that runs on LangChain components.
Microsoft Agent Framework (MAF) is a code SDK and runtime. MAF has no local visual builder: DevUI is a debugger, and Microsoft's visual designer is in the Azure Foundry cloud.
So there are two separate choices.

1. Do you need a visual builder at all?
Probably not. You write your agent pipelines in code, and flows you draw on a canvas are hard to diff, test and review. Langflow was already on the list of services to cut. Keep it only if you want quick prototyping or plan to share flows with people who don't code.

2. LangGraph vs MAF on merit, ignoring language
Medium confidence: the researchers didn't compare them side by side.

LangGraph	MAF
Maturity	About two years longer in production, large ecosystem	1.0 in April 2026, merging Semantic Kernel and AutoGen
Graph and state machine	Strongest part: checkpoints, interrupt() for human input, replay from an earlier state	Graph workflows with checkpoints and approval gates
Middleware	LangChain 1.x has about 19 built-in middlewares	Middleware at three levels (agent run, tool calls, chat client)
Observability	LangSmith is commercial; you'd add OpenTelemetry yourself	OpenTelemetry built in
MCP / A2A	MCP through adapters; A2A through community work	MCP built in; A2A was incomplete at 1.0
Ollama	Yes	Yes, through Microsoft.Extensions.AI
Languages	Python, JavaScript	.NET, Python, Go
Risk	ELv2 license on the hosted server only, which doesn't affect you	Microsoft keeps rebranding and reworking its agent stacks: Semantic Kernel into MAF, the AutoGen rewrite, and possibly Polyglot Notebooks
Verdict: LangGraph leads on maturity and on the state machine features, which matter most for the kanban-style workflow. MAF isn't a worse tool; it's younger. Picking it for C# wouldn't be choosing inferior tooling, just a less proven one. Your C# productivity and typed code are real advantages for anything you'll maintain alone.

What decides it
Sunk cost. AgentStack is already Python: a middleware pipeline, run persistence and a template layer are committed. Moving to MAF means rewriting that.
Where your agents actually run. Your pipeline agents are Claude Code sessions. The runtime only hosts local Ollama agents, and the pipeline MCP server works with any language, so this choice matters less than it looks.
Recommendation
Run a short spike before committing. Build one pipeline stage in both: claim a work item, pause for a human decision, resume from a checkpoint, apply one middleware. Compare lines of code, how fiddly the checkpoint and pause-for-input are, and how easy it is to trace. About a day's work gives real evidence instead of my medium-confidence table.

Without a spike: if AgentStack stays a personal tool you'll maintain for years, lean MAF. If you want the most proven runtime and to keep the existing code, stay on LangGraph. Drop Langflow either way.


worflow enforcement mcp is supposed to go in the repo at C:\Users\James\source\repos\AgentWorkflow . The work item management tooling is supposed to be offloaded and interfaced. it's basically a state machine with interface normalization, kinda. would langgraph or temporal with a specific kanban workflow configuration as a state machine get us anything? if this tool is purely workflow enforcement, the engine behind state transitions and such could be offloaded into the tools mentioned, likewise with work item management, then this is just a thin enforcement sort of tool? or does this not make sense and is too thin?
Show more
Bash Inspect AgentWorkflow repo state
IN
cd /c/Users/James/source/repos/AgentWorkflow && git log --oneline -10 && ls && (cat README.md 2>/dev/null | head -80)

OUT
Exit code 128
fatal: your current branch 'master' does not have any commits yet
Bash List AgentWorkflow repo contents
IN
cd /c/Users/James/source/repos/AgentWorkflow && ls -la && find . -maxdepth 3 -not -path './.git*' | head -50

OUT
total 41
drwxr-xr-x 1 James 197609    0 Sep 16 18:14 .
drwxr-xr-x 1 James 197609    0 Sep 25 10:55 ..
drwxr-xr-x 1 James 197609    0 Sep 16 17:47 .adl
drwxr-xr-x 1 James 197609    0 Sep 23 23:40 .git
drwxr-xr-x 1 James 197609    0 Sep 16 17:47 .github
-rw-r--r-- 1 James 197609  571 Sep 16 17:47 AgentWorkflow.slnx
-rw-r--r-- 1 James 197609 2368 Sep 16 17:46 agent-workflow-solution.adl.yaml
-rw-r--r-- 1 James 197609 3202 Sep 17 15:54 agent-workflow.adl.yaml
drwxr-xr-x 1 James 197609    0 Sep 16 17:47 docs
drwxr-xr-x 1 James 197609    0 Sep 16 17:47 src
drwxr-xr-x 1 James 197609    0 Sep 16 17:47 tests
drwxr-xr-x 1 James 197609    0 Sep 16 17:47 tools
.
./.adl
./.adl/workspace.lock
./agent-workflow-solution.adl.yaml
./agent-workflow.adl.yaml
./AgentWorkflow.slnx
./docs
./src
./src/AgentWorkflow.Application
./src/AgentWorkflow.Application/AgentWorkflow.Application.csproj
./src/AgentWorkflow.Application/bin
./src/AgentWorkflow.Application/obj
./src/AgentWorkflow.Domain
./src/AgentWorkflow.Domain/AgentWorkflow.Domain.csproj
./src/AgentWorkflow.Domain/bin
./src/AgentWorkflow.Domain/obj
./src/AgentWorkflow.Infrastructure
./src/AgentWorkflow.Infrastructure/AgentWorkflow.Infrastructure.csproj
./src/AgentWorkflow.Infrastructure/bin
./src/AgentWorkflow.Infrastructure/obj
./src/AgentWorkflow.Mcp
./src/AgentWorkflow.Mcp/AgentWorkflow.Mcp.csproj
./src/AgentWorkflow.Mcp/bin
./src/AgentWorkflow.Mcp/obj
./tests
./tests/AgentWorkflow.Tests
./tests/AgentWorkflow.Tests/AgentWorkflow.Tests.csproj
./tests/AgentWorkflow.Tests/bin
./tests/AgentWorkflow.Tests/obj
./tools
Shell cwd was reset to c:\Users\James\source\repos\CodeAnalyzer
Bash Read AgentWorkflow architecture definition
IN
cd /c/Users/James/source/repos/AgentWorkflow && cat agent-workflow.adl.yaml

OUT
namespace: agent-workflow
version: 1.0.0
import:
  - dotnet
  - technology
  - stdlib.scaffolding
  - hexagonal-architecture
  - stdlib

aw-library: !type
  extends: class-library
  language: csharp

agentworkflow: !software-namespace
  name: AgentWorkflow

agentworkflow-namespace: !software-namespace
  name: AgentWorkflow
  member-of: agentworkflow

application-namespace: !software-namespace
   name: AgentWorkflow.Application
   member-of: agentworkflow-namespace

application: !hexagonal-application
  name: Application
  description: Use cases, provider port (IWorkItemProvider), query abstraction, DTOs
  member-of: [agentworkflow, application-namespace]
  scaffold: !aw-library
  path: AgentWorkflow.Application

domain-namespace: !software-namespace
   name: AgentWorkflow.Domain
   member-of: agentworkflow-namespace

domain: !hexagonal-domain
  name: Domain
  description: Work-item aggregate, value objects, Flag/Relation entities, domain events
  member-of: [agentworkflow, domain-namespace]
  scaffold: !aw-library
  path: AgentWorkflow.Domain

infrastructure-namespace: !software-namespace
   name: AgentWorkflow.Infrastructure
   member-of: agentworkflow-namespace

infrastructure: !hexagonal-infrastructure
  name: Infrastructure
  description: IOptionsMonitor-bound ObsidianOptions
  member-of: [agentworkflow, infrastructure-namespace]
  scaffold: !aw-library
  path: AgentWorkflow.Infrastructure
  
infrastructure-obsidian-namespace: !software-namespace
  name: AgentWorkflow.Infrastructure.Obsidian
  member-of: infrastructure-namespace
  
infrastructure-obsidian: !hexagonal-infrastructure
  name: Infrastructure
  description: Obsidian REST transport adapter
  member-of: [agentworkflow, infrastructure, infrastructure-obsidian-namespace]
  scaffold: !aw-library
  path: AgentWorkflow.Infrastructure.Obsidian
  
 mcp-host-namespace: !software-namespace
  name: AgentWorkflow.Mcp
  member-of: agentworkflow-namespace
  
 mcp-host: !container
  name: MCP
  description: MCP server host, read/write tools, capability NotSupported logic
  member-of: [agentworkflow, agentworkflow-namespace]
  scaffold: !command-line
  path: AgentWorkflow.Mcp
  language: csharp
  properties:
  packages: [ModelContextProtocol]

# temporary boilerplate setup for system description
code-symbol: !type

parameter: !code-symbol
  $name: ''
  $return-type: !code-symbol

method-signature: !type
  $name: ''
  $return-type: !code-symbol
  $parameters: !collection
  $items: !code-symbol
  mode: pass-through

api-controller: !type
  $name: ''
  $methods: !collection
  $items: !method-signature
  mode: pass-through

command: !type
  returns: ""

query: !type

cqrs: !type
  $commands: !command
  $queries: !query

command-handler: !type
  $command: !command

query-handler: !type
  $query: !query
  
# Note: how to abstract capabilities out? Inputs, Outputs, name, description? could be
# methods that are in a component that is a controller, etc. Shape could flex based on desire

# cqrs / controllers
workitem-controller: !api-controller
  name: WorkItemController
  methods:
    items:
      - !method-signature
        name: something
        return-type: something
        parameters:
          -
Shell cwd was reset to c:\Users\James\source\repos\CodeAnalyzer
Checked AgentWorkflow. It's a scaffold with no commits yet: Domain, Application (with an IWorkItemProvider port), an Obsidian infrastructure adapter, and an MCP host, all C#.

Would LangGraph or Temporal add anything?
LangGraph: no. It orchestrates LLM calls within a single run, in-process and in Python. Your work items live for days and are moved by outside agents. That's a different job.

Temporal: little for enforcement.

You'd gain: durable timers (claim leases, nudges about stale items), a full history of each item, retries, and signals for human decisions. The .NET SDK (Temporalio) exists.
You'd pay:
Running a server plus a database.
Workflow code has to be deterministic.
Two sources of truth: Temporal's history and the status field in the vault or tracker. Keeping them in sync is exactly the bug class you're trying to remove.
The engine is the smallest part. About 8 states, a transition table and guards come to roughly 100–200 lines. Handing that to a platform saves almost nothing.
Better fit: the Stateless library. It's a mature C# state machine library (medium confidence on recent release activity) with permitted triggers per state, guard clauses, and DOT graph export. Load the kanban definition from YAML into Stateless configuration. That gives you configuration over hard-coding, runs in-process, and needs no server.

Is it too thin?
No. Thin is the right design. It's a policy enforcement point plus an anti-corruption layer over work-item providers. The value is in what no engine or tracker provides:

Tool access gated by role and stage, so agents see only the calls legal right now.
Context sliced per stage, which is where the tokens are saved.
Stage outputs checked against a schema, with DoR and DoD as transition guards.
Claim and lease semantics: a lease expiry timestamp checked in a guard, no timers needed.
The decisions queue and flags as the only legal ways out of a stage.
One normalized interface over Obsidian, GitHub or Linear through IWorkItemProvider.
The bigger risk is the opposite of too thin: scope creep until it becomes a tracker. The provider port prevents that, so keep storage out.

Where Temporal does fit later
Orchestration, not enforcement: deciding which agent runs next, dispatching it, retrying on failure, and waking stalled items. That's durable, long-running and timer-heavy, which is Temporal's strength. Keep it as a separate component that calls AgentWorkflow's MCP tools like any other client. Don't build it until the dispatcher's manual loop actually hurts.

Recommendation
AgentWorkflow: Stateless loaded from a YAML workflow definition, guards and schemas per stage, and IWorkItemProvider with the vault as the source of truth. No transition state lives in AgentWorkflow itself.
Orchestrator: deferred. Temporal is the candidate if dispatch needs durability.
The same work item from before, but for the AgentWorkflow repo: should I file it (use cases, acceptance criteria, Stateless and YAML direction)?


does lang flow / lang chain already solve this workflow thing we're talking about?
No. They solve neighbouring problems, not this one. Medium-high confidence.

Tool	What it gives	Why it doesn't solve AgentWorkflow
Langflow	Visual flows, each running for a single request. Flows can be exposed as MCP tools.	No work-item lifecycle, no state that lasts between runs, no role gating, no leases. You could wire claim and submit as flows, but you'd be rebuilding AgentWorkflow on a canvas, and it would be harder to test.
LangChain middleware	Tool gating (wrap_tool_call), approval steps, call limits, dynamic tool selection	It only applies to agents running inside LangChain. Your agents are Claude Code sessions, where the equivalent is hooks plus the set of MCP tools they're given. That tool layer is AgentWorkflow.
LangGraph	The closest fit. A work item could be one long-lived thread (thread_id = WI id), with checkpoints stored in Postgres and interrupt() for decisions.	It has the same drawbacks as Temporal. State lives in the checkpoint store, so the vault becomes a second source of truth. It's Python, while your repo is C#. External clients would call a server you host. It adds nothing on context slicing, schema-checked outputs, or putting one interface over different trackers.
The part nothing covers is enforcement for agents you don't host (Claude Code, Copilot, Goose), normalized across trackers. Frameworks only enforce inside their own runtime. MCP tools plus hooks are the only enforcement point every client respects.

So AgentWorkflow stays as designed. LangChain middleware only becomes relevant if AgentStack hosts local agents, and even then those agents would call AgentWorkflow's tools like any other client.


Ok, so how does our MCP enforce? should it be something that we'd use inside langflow maybe? but it would have its own state machine defined by some other mechanism? need to ensure we clarify what we're doing there. maybe we have IWorkItemSystem, IWorkflowSystem, etc. and those feed us and allow us to modify work items and work flow states/transitions? maybe even split them into read/write forms, so IWorkItemStore or something?
How the MCP enforces
An MCP server can't force an agent to use it. Enforcement only holds if these layers are all in place:

Take away every other write path. This is the one that matters. Pipeline agents lose the obsidian MCP and get a Write/Edit deny on the vault path. Otherwise the rules are only advice, because an agent can edit a note's status: directly.
The server checks every mutation. Each write passes the transition guard, the role check and the output schema. Anything illegal is rejected with a reason, so the agent can correct itself.
Each role sees a different tool list. Each role connects with its own identity (a server entry per role, e.g. --role dev), and the server lists only the tools legal for that role and stage. MCP supports changing the tool list during a session. Medium confidence that Claude Code subagents can each be scoped to different MCP servers; verify.
Hooks cover anything outside MCP. A PreToolUse hook asks AgentWorkflow whether a file edit falls inside the claimed task's scope.
Reconcile edits made outside the server. Humans still edit the vault. Validate on read, and flag an item whose state couldn't have been reached through a legal transition instead of trusting it.
Langflow
Langflow would be one more client. It calls AgentWorkflow's MCP tools like Claude Code does. It doesn't host the enforcement and doesn't get its own state machine. There is one workflow definition, and AgentWorkflow resolves it; a second definition would bring back two sources of truth.

Ports
Your split is right. I'd name the ports by what they do rather than by "System":

Port	Direction	Adapters	Notes
IWorkItemReader	read	Obsidian, GitHub, Linear	Queries and context slices. Some adapters are read-only, e.g. reporting sources.
IWorkItemWriter	write	Obsidian, GitHub, Linear	Only the enforcement use cases call it. It needs an optimistic concurrency token (etag or mtime) because humans edit the vault too.
IWorkflowDefinitionSource	read	YAML file, Jira workflow, GitHub Projects status field, Linear states	Returns the domain WorkflowDefinition. Leave the write side out until you need it (YAGNI).
IActorContext	read	per-session role and identity	Feeds the role checks.
IGuard (composable)	—	DoR, DoD, schema check, lease check, file scope	Transition guards, plugged in from configuration.
IContextProjection	—	one per stage	The token saving: returns only the slice a stage needs.
The per-provider capability checks in your ADL scaffold (which return NotSupported) sit on the reader and writer.
When the workflow comes from an external system such as Jira, legal transitions are the intersection of Jira's rules and yours. AgentWorkflow is stricter and never looser. If the tracker rejects a move you allowed, the writer surfaces that error.
Correction: earlier I suggested the Stateless library. Your Domain references nothing, so Stateless can't go there. Transition checking is about 100–200 lines, so write it by hand in Domain as a WorkflowPolicy domain service over WorkflowDefinition. That keeps it pure, testable and free of dependencies. Stateless is only worth it in Infrastructure if you want its DOT graph export, and that isn't worth an extra port.

Flow for one call (submit)

agent → MCP submit(item, output)
  → IActorContext: role
  → IWorkItemReader: item + concurrency token
  → IWorkflowDefinitionSource: definition
  → WorkflowPolicy: transition legal for role/state? guards pass? output schema valid?
  → IWorkItemWriter: new state + transition timestamp (token-checked)
  → domain event (dashboard, decisions queue, orchestrator)
State lives only in the work-item store. AgentWorkflow itself holds no state.

Should I write this up as the AgentWorkflow work item (use cases, acceptance criteria, ports table, enforcement layers)?


ok, so work item and workflow and workflow definition are just business objects/domain concepts, so the interfaces to read/write should be simililar, need to normalize that; is there a C# state machine definition library? is that valuable?
Normalizing the ports
The same generic pair of ports works for every aggregate:


public interface IReader<TId, TAggregate>
{
    Task<Versioned<TAggregate>?> GetAsync(TId id, CancellationToken ct);
    IAsyncEnumerable<Versioned<TAggregate>> QueryAsync(ISpecification<TAggregate> spec, CancellationToken ct);
}

public interface IWriter<TId, TAggregate>
{
    Task<ConcurrencyToken> SaveAsync(TAggregate aggregate, ConcurrencyToken expected, CancellationToken ct);
}

public sealed record Versioned<T>(T Value, ConcurrencyToken Token);
An aggregate that needs specific queries gets a narrow interface extending the generic one, e.g. IWorkItemReader : IReader<WorkItemId, WorkItem>. This avoids the usual complaint about generic repositories (leaky, catch-all query methods) while keeping the ports consistent (DRY).
Each adapter implements the pairs it supports, and the capability checks (NotSupported) stay per adapter.
Separate the domain concepts before you add a third aggregate:

WorkflowDefinition: the template of states, transitions, guards, role permissions, and per-stage context slices and schemas.
Workflow instance state: just the work item's current status. It isn't a separate aggregate, so IWorkflowReader doesn't exist.
TransitionRecord: the history of moves (who, when, from, to). Add it only if history needs to live outside the item, e.g. for the dashboard's throughput and cycle-time numbers. Otherwise store it on the item.
That leaves two aggregates, WorkItem and WorkflowDefinition, plus possibly TransitionRecord, all behind the same generic ports.

C# state machine libraries
Library	What it is	Fit
Stateless (dotnet-state-machine)	Fluent setup, guards, substates, parameterized triggers. It can keep state outside the machine (new StateMachine<S,T>(() => item.Status, s => item.Status = s)), list permitted triggers, and export DOT graphs, possibly Mermaid too (medium).	Best of the libraries
MassTransit state machines (formerly Automatonymous)	Sagas	Tied to MassTransit, so no
Appccelerate.StateMachine	Hierarchical states	Older; I'm unsure it's still maintained
Elsa Workflows / Workflow Core	Full workflow engines, Elsa with a designer	Too heavy; brings back two sources of truth
Definition standards: SCXML, BPMN	Standard state chart formats	No well-maintained .NET SCXML library that I know of (low-medium confidence); BPMN is overkill
Is Stateless worth it? Marginally, no.
What it would add:

GetPermittedTriggers, which maps directly onto "which tools are legal right now".
Graph export, useful for docs and a dashboard diagram.
Substates, if a stage later needs internal steps.
Why it doesn't pay off:

It's configured in code. You still need your own WorkflowDefinition model and a YAML loader, so it doesn't remove the definition layer, which is the part that actually varies.
Domain can't reference it, so it would sit in Infrastructure behind yet another port, for about 150 lines of logic.
Its sweet spot is state machines defined in code. Yours are defined in configuration and come from outside (YAML today, maybe Jira states later).
Recommendation: keep WorkflowDefinition and WorkflowPolicy in Domain, with no dependencies. Write the Mermaid export yourself (about 20 lines), and validate the YAML with a JSON Schema. Revisit Stateless only if you need hierarchical states.