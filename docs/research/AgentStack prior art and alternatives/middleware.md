# Middleware pipelines around agent/LLM calls — prior art (as of 2026-09-25)

## Is a composable middleware pipeline around agent calls novel?

### Takeaway
No. Composable pre/post middleware around model calls, tool calls, and agent runs is a standard, shipped feature in every major agent framework (LangChain 1.x, Microsoft Agent Framework, Google ADK, Pydantic AI, OpenAI Agents SDK) and every major gateway (LiteLLM, Kong). Even the example stage "LLMLingua-2 compression" ships as a Kong enterprise plugin and is a proposed LiteLLM callback. Any novelty lies in the *cross-tool* scope (one pipeline applied to Claude Code + LangGraph + others), not in the pipeline pattern.

### Cited Findings
- LangChain docs list built-in middlewares for summarization, HITL, tool selection, tool retry, model fallback, model-call limit, and PII — [LangChain middleware](https://docs.langchain.com/oss/python/langchain/middleware)
- Microsoft Agent Framework: "Middleware ... intercept, modify, and enhance agent interactions ... cross-cutting concerns such as logging, security validation, error handling" — [MS Learn, updated 2026-08-25](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)
- Google ADK plugins "apply to all agents/tools/LLMs in the Runner" for "logging, policy, monitoring, global caching" — [ADK plugins](https://adk.dev/plugins/)
- Kong AI Prompt Compressor plugin uses LLMLingua 2 — [Kong docs](https://developer.konghq.com/plugins/ai-prompt-compressor/)

### Inferences
- Pipeline pattern = commodity. Positioning must rest on cross-tool reach, local-first operation, or specific stage quality — not the chain itself.

### Gaps
- None for this headline question.

## LangChain 1.x / LangGraph agent middleware — exact API and built-ins

### Takeaway
`create_agent(..., middleware=[...])` with node-style hooks (`before_agent`, `before_model`, `after_model`, `after_agent`) and wrap-style hooks (`wrap_model_call`, `wrap_tool_call`); onion composition; ~19 built-ins including summarization, PII, HITL, retries, fallbacks, call limits, context editing.

### Cited Findings
- Node-style hooks: `before_agent` (once before start), `before_model` (before each model call), `after_model` (after each response), `after_agent` (once at end). Wrap-style: `wrap_model_call`, `wrap_tool_call` — [LangChain custom middleware](https://docs.langchain.com/oss/python/langchain/middleware/custom)
- Decorators: `@before_agent`, `@before_model`, `@after_model`, `@after_agent`, `@wrap_model_call`, `@wrap_tool_call`, plus `@dynamic_prompt`, `@hook_config`; class form subclasses `AgentMiddleware` — [same](https://docs.langchain.com/oss/python/langchain/middleware/custom)
- Order for `middleware=[m1,m2,m3]`: before_* first→last; wrap hooks nest (m1 wraps m2 wraps m3 wraps model); after_* last→first — [same](https://docs.langchain.com/oss/python/langchain/middleware/custom)
- Control flow: node hooks return `{"jump_to": "end"|"tools"|"model"}`, requires `can_jump_to=[...]`; middleware can extend state via `state_schema` subclassing `AgentState` — [same](https://docs.langchain.com/oss/python/langchain/middleware/custom)
- Built-ins (provider-agnostic): ToolErrorMiddleware, ToolRetryMiddleware, ModelRetryMiddleware, ModelFallbackMiddleware, SummarizationMiddleware, HumanInTheLoopMiddleware, ModelCallLimitMiddleware, ToolCallLimitMiddleware, PIIMiddleware, TodoListMiddleware, LLMToolSelectorMiddleware, ProviderToolSearchMiddleware, ShellToolMiddleware, FilesystemMiddleware, SubAgentMiddleware, RubricMiddleware (LLM-as-judge), FilesystemFileSearchMiddleware, ContextEditingMiddleware, LLMToolEmulator — [LangChain built-in middleware](https://docs.langchain.com/oss/python/langchain/middleware/built-in)
- LLMLingua has a LangChain integration (compressor), predating middleware — [LLMLingua repo](https://github.com/microsoft/LLMLingua)

### Inferences
- No built-in LLMLingua/prompt-compression middleware in the list; compression in LangChain = SummarizationMiddleware (LLM summary) or ContextEditingMiddleware (trim tool results). A token-classifier compression middleware is a trivial `wrap_model_call` / `before_model` custom middleware.
- Middleware only applies to agents built with `create_agent`; hand-built LangGraph graphs don't get it automatically (medium confidence, based on API shape).

### Gaps
- Exact current package version not captured (docs page didn't state it).
- JS/TS parity not checked.

## Microsoft Agent Framework (SK + AutoGen successor); Semantic Kernel filters

### Takeaway
Three middleware layers: agent run, function (tool) invocation, and chat client (per model call). Chain-of-responsibility with `next`/`call_next`; agent-level wraps run-level. Also "Agent Hooks" as a fail-closed control boundary. Available in .NET, Python, and Go.

### Cited Findings
- .NET: agent run middleware, function-calling middleware, `IChatClient` middleware; registered via `agent.AsBuilder().Use(...).Build()` and `chatClient.AsBuilder().Use(...)`; each calls next in chain — [MS Learn](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)
- Function middleware can set `FunctionInvocationContext.Terminate = true` to end the tool loop (warning: may leave history inconsistent) — [same](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)
- Python: `AgentMiddleware`, `FunctionMiddleware`, `ChatMiddleware` (`process(context, call_next)`) or `@agent_middleware`/`@function_middleware`/`@chat_middleware`; chat middleware runs inside the function loop, so on every model call including tool-result round trips — [same](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)
- Order: agent `[A1,A2]` + run `[R1,R2]` → `A1→A2→R1→R2→Agent→R2→R1→A2→A1`; early exit via `MiddlewareTermination`; result override supported for streaming and non-streaming — [same](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)
- Doc points to "Agent Hooks" for "a standardized, fail-closed control boundary spanning agent, chat, and function middleware" — [same](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)
- Go: `agent.Middleware` interface; built-ins include OpenTelemetry (`otelprovider`), run logger, tool auto-call, structured output — [same](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware)

### Inferences
- `IChatClient` middleware comes from Microsoft.Extensions.AI, so .NET compression/guardrail stages written there work with any M.E.AI consumer, not just Agent Framework. Most relevant prior art for a .NET implementation.

### Gaps
- Semantic Kernel filters (`IFunctionInvocationFilter`, `IPromptRenderFilter`, `IAutoFunctionInvocationFilter`) not re-verified this session; from training data (possibly stale). SK's current maintenance status vs Agent Framework not checked.
- Agent Hooks page not fetched.

## OpenAI Agents SDK, Google ADK, Pydantic AI, CrewAI, LlamaIndex

### Takeaway
All have hook points. OpenAI centres on guardrails (tripwires) and not a general middleware chain; ADK has the most complete global plugin system; Pydantic AI has hooks and `before_model_request` that can rewrite messages/swap models.

### Cited Findings
- OpenAI Agents SDK: input guardrails (first agent only; parallel by default, or blocking), output guardrails (final agent only), tool guardrails wrapping `FunctionTool` (not hosted tools); tripwire exceptions `InputGuardrailTripwireTriggered`, etc. — [OpenAI Agents SDK guardrails](https://openai.github.io/openai-agents-python/guardrails/)
- ADK plugin callbacks: `on_user_message_callback`, `before_run_callback`, `before/after_agent_callback`, `before/after_model_callback`, `on_model_error_callback`, `before/after_tool_callback`, `on_tool_error_callback`, `on_event_callback`, `after_run_callback` — [ADK plugins](https://adk.dev/plugins/)
- ADK precedence: plugin callbacks run before agent callbacks; non-null return from a plugin skips the agent callback. Prebuilt plugins: Reflect and Retry Tools, BigQuery Analytics, Model Armor, Context Filter, Global Instruction, Save Files as Artifacts, Logging — [ADK plugins](https://adk.dev/plugins/)
- Pydantic AI: `Hooks` instance with `@hooks.on`; `before_model_request` gets `ModelRequestContext` (model, messages, model_settings, params), can swap model or `SkipModelRequest(response)`; wrap form `model_request` — [Pydantic AI hooks](https://pydantic.dev/docs/ai/core-concepts/hooks/)
- LlamaIndex supports LongLLMLingua as a node postprocessor — [LLMLingua repo](https://github.com/microsoft/LLMLingua)

### Inferences
- Guardrail-as-parallel-tripwire (OpenAI) is a latency optimisation the linear onion model (LangChain) doesn't give; worth noting as a composition-model choice.

### Gaps
- OpenAI `RunHooks`/`AgentHooks` (lifecycle: on_agent_start, on_llm_start, on_tool_start etc.) not verified on the fetched page; training data says they exist but are observational (possibly stale).
- CrewAI hooks (`before_llm_call`/`after_llm_call`, tool hooks) not found in search; unverified.

## Proxy-level pipelines (LiteLLM, Portkey, Kong, Envoy AI Gateway, NeMo Guardrails, Guardrails AI)

### Takeaway
Gateways offer framework-agnostic pre/post pipelines at the HTTP layer. LiteLLM guardrails have `pre_call`/`during_call`/`post_call`/`logging_only` modes with many vendor integrations; Kong ships LLMLingua-2 compression (enterprise). Any client that honours a base URL (including Claude Code) can use them.

### Cited Findings
- LiteLLM guardrail modes: `pre_call`, `post_call`, `during_call` (parallel with LLM, response waits), `logging_only`; combinable as a list — [LiteLLM guardrails](https://docs.litellm.ai/docs/proxy/guardrails/quick_start)
- LiteLLM providers: Aporia, Lakera, Bedrock, Presidio, Guardrails AI, Azure Content Safety, Generic Guardrail API, OpenAI Moderation, Cato Networks; multiple guardrails run in sequence, first block stops — [same](https://docs.litellm.ai/docs/proxy/guardrails/quick_start)
- Kong AI Prompt Compressor: LLMLingua 2, ratio or target-token modes, conditional rules by prompt length, selective compression via `<LLMLINGUA>` tags in AI RAG Injector templates; Kong Gateway 3.11+, enterprise-only; compressor runs as a separate private Docker service — [Kong plugin](https://developer.konghq.com/plugins/ai-prompt-compressor/); [Kong search results / API spec](https://developer.konghq.com/plugins/ai-prompt-compressor/api/)
- Claude Code can be pointed at LiteLLM via `ANTHROPIC_BASE_URL` (LiteLLM serves `/v1/messages`) — [LiteLLM Claude Code docs](https://docs.litellm.ai/docs/proxy/client_setup/claude_code); Anthropic documents LLM gateways for auth, usage tracking, cost controls, audit, routing — [Anthropic LLM gateway docs](https://docs.anthropic.com/en/docs/claude-code/llm-gateway)
- Supply-chain caveat: LiteLLM PyPI 1.82.7 and 1.82.8 reportedly shipped credential-stealing malware (per search summary of Anthropic/LiteLLM docs; verify before citing) — [LiteLLM Claude Code docs](https://docs.litellm.ai/docs/proxy/client_setup/claude_code)

### Inferences
- Gateway layer already solves "same pipeline for Claude Code + LangGraph + anything" for model-call stages (compression, PII, guardrails, cost/rate limits, logging). It can't see tool calls executed locally by the agent.

### Gaps
- Portkey, Envoy AI Gateway, NeMo Guardrails (Colang rails: input/output/dialog/retrieval/execution), Guardrails AI (validators/Hub) not fetched this session — tool budget. Training-data knowledge only, possibly stale.
- LiteLLM custom callback method names (`async_pre_call_hook`, `async_post_call_success_hook`, `async_moderation_hook`) from training data; fetched page only confirmed `apply_guardrail`.

## Claude Code hooks as agent-side middleware

### Takeaway
Claude Code hooks are a rich event bus (tool, prompt, session, subagent, compaction, permission events) with command/http/mcp_tool/prompt/agent handler types, but there's no pre-model-request hook to rewrite the model payload. Matching hooks run in parallel, not as an ordered chain. Payload rewriting needs a gateway.

### Cited Findings
- Events include `SessionStart/End`, `UserPromptSubmit` (block, `additionalContext`), `PreToolUse` (block, `updatedInput`), `PostToolUse`, `PostToolUseFailure`, `PostToolBatch`, `PermissionRequest`, `PermissionDenied`, `SubagentStart/Stop`, `Stop`, `PreCompact/PostCompact`, `PreModelSwitch`, `InstructionsLoaded`, `ConfigChange`, `FileChanged`, `Notification`, and more — [Claude Code hooks](https://code.claude.com/docs/en/hooks)
- Handler types: `command`, `http`, `mcp_tool`, `prompt`, `agent` (experimental) — [same](https://code.claude.com/docs/en/hooks)
- "All matching hooks run in parallel"; any deny/exit 2 blocks — [same](https://code.claude.com/docs/en/hooks)
- No hook intercepts or modifies the model request itself (system prompt/messages/params) — [same](https://code.claude.com/docs/en/hooks) (summariser statement; medium confidence)

### Inferences
- Hooks = policy/observability middleware for tool calls and prompts; not a transform pipeline. Parallel execution means no ordered composition (e.g., compress → then guard) inside hooks.
- Summariser claimed PostToolUse can't modify; my training data suggests PostToolUse can return `decision: block` + reason and in some versions `updatedMCPToolOutput`. Low-medium confidence; verify.

### Gaps
- Summariser's "first `updatedInput` wins" rule not independently confirmed.

## Is LLMLingua-2 offered as middleware/plugin? Quality/latency evidence for coding agents

### Takeaway
Yes: Kong (shipped, enterprise), LiteLLM (proposed issue, open/stale), LangChain/LlamaIndex/Prompt flow (retriever/postprocessor integrations, not agent middleware). Evidence for coding agents is weak-to-negative: format loss hurts agent tasks; code-specific or latent-vector methods do better.

### Cited Findings
- LiteLLM issue #29320 (opened 2026-05-30, open, labelled stale, no maintainer response visible): LLMLingua-2 as a callback, opt-in per request/key/team, fail-open, `compression_trigger: 200000` tokens, `max_compaction_ms: 2000` — [LiteLLM #29320](https://github.com/BerriAI/litellm/issues/29320)
- Prompt flow has an LLMLingua prompt compression tool — [Prompt flow docs](https://microsoft.github.io/promptflow/integrations/tools/llmlingua-prompt-compression-tool.html)
- LLMLingua-2 = BERT-level token classifier distilled from GPT-4, task-agnostic, claimed 3x–6x faster than LLMLingua — [LLMLingua repo](https://github.com/microsoft/LLMLingua); [paper](https://arxiv.org/pdf/2403.12968)
- LLMLingua-2 "exhibits a significant performance drop as the compression rate increases ... loss of format crucial for agent tasks leads to substantial performance drops" (search snippet; source paper not isolated — likely CompressionAttack or the randomized-trial paper) — [arXiv 2510.22963](https://arxiv.org/html/2510.22963v2)
- Repo-level code tasks (Feng et al., 2026-04-15): 8 compression methods; at 4x, continuous latent vector methods beat full context by up to 28.3% BLEU; up to 50% end-to-end latency reduction — [arXiv 2604.13725](https://arxiv.org/abs/2604.13725)
- Code-specific compression (CodePromptZip) benchmarks against LLMLingua/LongLLMLingua/LLMLingua-2 for code RAG — [arXiv 2502.14925](https://arxiv.org/pdf/2502.14925)
- Compression opens an attack surface in agents — [CompressionAttack](https://arxiv.org/html/2510.22963v2)

### Inferences
- The "skip below 2k tokens" threshold is consistent with gateway practice (Kong length-conditional rules; LiteLLM trigger + latency budget), but LiteLLM's proposed trigger is 200k, suggesting compression is seen as worth it only on very long contexts.
- For coding agents, token-dropping compressors risk corrupting code/JSON/tool-call syntax; safer to scope to prose/retrieved docs (Kong's `<LLMLINGUA>` selective tags do exactly this).

### Gaps
- No direct benchmark of LLMLingua-2 on SWE-bench-style agent loops found.
- Latency of LLMLingua-2 on CPU for 2k–50k tokens not found in primary sources.
- Paper 2603.23525 (pre-registered randomized trial, production orchestration) and 2604.02985 (latency/quality in the wild) found but not read — relevant.

## Where framework middleware falls short: is the cross-tool gap real?

### Takeaway
Partly. For model-call stages, gateways (LiteLLM, Kong, Portkey) already give a cross-tool pipeline to any client with a configurable base URL, Claude Code included. The real gap is unified *tool-call/agent-lifecycle* middleware across tools: each framework has its own hook API (LangChain `wrap_tool_call`, MAF function middleware, ADK `before_tool_callback`, Claude Code `PreToolUse`), and nothing found normalises them into one pipeline definition.

### Cited Findings
- Framework middleware is scoped to its own runtime: ADK plugins to the Runner, MAF to agent/chat client, LangChain to `create_agent` — [ADK](https://adk.dev/plugins/); [MS Learn](https://learn.microsoft.com/en-us/agent-framework/user-guide/agents/agent-middleware); [LangChain](https://docs.langchain.com/oss/python/langchain/middleware/custom)
- Claude Code exposes tool/prompt hooks but no model-request hook; routing through a gateway via `ANTHROPIC_BASE_URL` is the documented path for centralised controls — [Claude Code hooks](https://code.claude.com/docs/en/hooks); [Anthropic LLM gateway](https://docs.anthropic.com/en/docs/claude-code/llm-gateway)
- OpenAI tool guardrails don't cover hosted tools — [OpenAI guardrails](https://openai.github.io/openai-agents-python/guardrails/)

### Inferences
- Viable architecture: gateway for model-call stages + thin per-framework adapters (Claude Code hook → HTTP, LangChain middleware, MAF middleware) calling one shared policy/pipeline service for tool-call stages. Claude Code's `http` hook type makes that adapter cheap.
- Differentiation risk: LiteLLM + Claude Code `http` hooks already covers much of this with config, no new product. Novelty claim should be narrow.

### Gaps
- Didn't search for existing cross-framework hook normalisers (e.g., OpenTelemetry GenAI semantic conventions cover tracing only; MCP gateways; agent-policy projects). Needs a follow-up search before claiming the gap is unfilled.
