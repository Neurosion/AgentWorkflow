# Composable agent configuration templates — prior art (as of 2026-09-25)

Design under test: "agent template" = partial agent config (prompt fragment, tools, model provider/name, temperature, max_tokens, memory type) + per-field merge rule (REPLACE / APPEND / MERGE / SKIP) + priority; N templates applied in order to base agent -> effective agent.

## Q1. Agent-framework equivalents

### Takeaway
No verified agent framework ships ordered, multi-template composition with per-field merge rules. Closest: Continue.dev (`uses` + `override` blocks, deep merge; product now shut down), Goose (Jinja `{% extends %}` block inheritance, settings precedence chain), Claude Code (skills preloaded additively into subagents; name-collision priority, no extends). Most others: single-file declarative agents, or code-level clone/copy.

### Cited Findings
- Continue.dev `config.yaml` supports `uses:` (hub/file reference), `with:` (params/secrets), `override:` (selective property change, e.g. `defaultCompletionOptions.temperature: 0.8`). Docs do not state append vs replace for `rules`/`models` arrays. — [Continue config.yaml reference](https://docs.continue.dev/reference)
- Continue "unrolls" blocks into flat `AssistantUnrolled`; `uses` blocks fetched from registry and merged with local `override`; workspace blocks deep-merged into global assistant; `BlockDuplicationDetector` dedups blocks; logic in `merge.ts`. Array merge semantics not documented. (Secondary source: DeepWiki auto-generated from repo; medium confidence.) — [DeepWiki: YAML Blocks and Composition](https://deepwiki.com/continuedev/continue/5.2-yaml-blocks-and-composition)
- Continue acqui-hired by Cursor ~2026-06-16; final release v2.0.0 on 2026-06-19; cloud data deleted after 2026-07-15; repo read-only (Apache 2.0). — [The New Stack](https://thenewstack.io/cursor-acquires-continue-coding/); [Bodega One](https://www.bodegaone.ai/blog/cursor-acquires-continue-dev)
- Goose recipes: fields `instructions`/`prompt`, `parameters`, `extensions` (with `available_tools` subset), `settings` (`goose_provider`, `goose_model`, `temperature`, `max_turns`), `response` (JSON schema), `retry`, `sub_recipes`. Precedence: subagent override > recipe settings > env vars > defaults. Inheritance via Jinja `{% extends "parent.yaml" %}` + `{% block %}`; child instructions replace parent unless block-structured. Sub-recipes do not inherit parent instructions; run independently with passed `values`. Explicit `extensions` block disables default platform extensions (implicit REPLACE on tools). — [Goose Recipe Reference](https://goose-docs.ai/docs/guides/recipes/recipe-reference/)
- Claude Code subagents: frontmatter `tools` (inherits all if omitted), `disallowedTools` (subtracted), `model` (inherits), `permissionMode`, `effort` (inherit), `skills` (full skill content preloaded, additive), `memory` (user/project/local), `hooks`, `mcpServers`, `maxTurns`, `omitClaudeMd`, etc. Same-name priority: managed > `--agents` CLI > project `.claude/agents/` > user `~/.claude/agents/` > plugin; closest directory wins. Docs: "No built-in composition/extends mechanism exists." — [Claude Code subagents](https://code.claude.com/docs/en/sub-agents)
- Microsoft Agent Framework declarative agents: YAML/JSON `kind: Prompt`, `name`, `description`, `instructions`, `model` (`id`, `connection`, `options.temperature/topP`), `outputSchema`, tools. No include/extends/merge shown in docs (page updated 2026-08-25). Package went beta -> RC in 2026. — [MS Learn: Declarative Agents](https://learn.microsoft.com/en-us/agent-framework/agents/declarative); [Python 2026 changes](https://learn.microsoft.com/en-us/agent-framework/support/upgrade/python-2026-significant-changes)
- Google ADK Agent Config: YAML `name`, `model` (Gemini only), `description`, `instruction`, `tools`, `sub_agents` via `config_path`. Experimental. No inheritance/merge documented. — [ADK Agent Config](https://adk.dev/agents/config/)
- OpenAI Agents SDK: `agent.clone(**changes)` = shallow `dataclasses.replace`; list fields (tools, handoffs) shared unless new list passed. Dynamic instructions via function(agent, context). No multi-source instruction composition documented. — [OpenAI Agents SDK: Agents](https://openai.github.io/openai-agents-python/agents/)

### Inferences
- Pattern across frameworks: composition via (a) delegation (sub-agents/sub-recipes/handoffs — separate contexts, no merge), (b) single-parent override (Continue `override`, Goose `extends`, OpenAI `clone`), (c) additive injection of prompt modules (Claude Code `skills`, Continue rules). None found with N-ary ordered templates + declared per-field strategy + priority. Design appears novel *in agent-framework space*, not in config-tooling space (Q2).
- Implicit merge rules already exist but are hardcoded per field: Claude Code tools = allowlist minus denylist; skills = append; model = replace-or-inherit. Goose explicit extensions = replace defaults. The proposed design makes these explicit/configurable — genuine improvement in transparency.
- Continue was the closest "blocks -> assistant" model and is now dead; low risk of direct competitor, but also a signal that the hub/blocks marketplace model didn't sustain a standalone product (weak evidence; acquisition reasons undisclosed).

### Gaps
- Not fetched this session (training knowledge, pre-2026, possibly stale): CrewAI (`agents.yaml`/`tasks.yaml` + `@CrewBase` decorators, YAML keys map to Agent args, no layering known); Semantic Kernel prompt templates (Handlebars/Liquid `config.json` execution settings per service); Letta agent templates/agent file `.af` (snapshot, not composition); Dify/Flowise (app templates = copy, not merge); GitHub Copilot custom agents / `.chatmode.md` / `.instructions.md` with `applyTo` globs (instructions concatenated); Cursor `.mdc` rules (`alwaysApply`, globs; all matching rules concatenated); AGENTS.md (nested files, closest wins by convention); Mastra, PydanticAI (code-level; PydanticAI `instructions` from multiple decorators are concatenated — unverified). Verify before relying.
- Continue `merge.ts` actual array semantics unverified (raw fetch 404; path changed or repo archived).

## Q2. General config-composition tools with per-field merge semantics

### Takeaway
Replace/append/merge/skip + priority is well-trodden in config tooling. Nix module system is the strongest match (per-option type-defined merge, numeric override priorities, numeric ordering for list/string concatenation). Kustomize SMP has per-field `patchStrategy` + in-document `$patch` directives. Python `deepmerge` has per-type append/prepend/override/use_existing. The proposed design is a re-combination, not new.

### Cited Findings
- Nix priorities (lower number wins): `mkVMOverride` = 10, `mkForce` = 50, `mkImageMediaOverride` = 60, plain definition = `defaultOverridePriority` 100, `mkDefault` = 1000, `mkOptionDefault` = 1500. Ordering: `mkBefore` = `mkOrder 500`, default 1000, `mkAfter` = `mkOrder 1500`. — [nixpkgs lib/modules.nix](https://github.com/NixOS/nixpkgs/blob/master/lib/modules.nix) (fetched raw 2026-09-25)
- Nix merges multiple definitions per option type: lists concatenated; "unique" options error if defined multiple times at same priority ("The unique option ... is defined multiple times"); `mkForce` overrides; `mkBefore` controls position. — [NixOS manual](https://nixos.org/manual/nixos/stable/#sec-option-definitions)
- Kubernetes strategic merge patch: `$patch: replace|delete|merge`, `$retainKeys`, `$deleteFromPrimitiveList`, `$setElementOrder`; schema tags `patchStrategy` (merge/replace/retainKeys) + `patchMergeKey` (list element identity, usually `name`). Doc self-flags as old; Server-Side Apply recommended. — [SMP design doc](https://github.com/kubernetes/community/blob/master/contributors/devel/sig-api-machinery/strategic-merge-patch.md)
- Hydra: defaults list order; "last one wins" for same value; dicts combined; `_self_` positions the current config (default last); `override` keyword for group options; `package` relocates content. — [Hydra Defaults List](https://hydra.cc/docs/advanced/defaults_list/)
- Python `deepmerge`: list strategies `append`/`override`/`prepend`; dict `merge`/`override`; fallback `override`/`use_existing`; type-conflict `override`/`override_if_not_empty`/`use_existing`. — [deepmerge strategies](https://deepmerge.readthedocs.io/en/latest/strategies.html)

### Inferences
- Mapping: REPLACE = Nix plain def / deepmerge override / SMP replace; APPEND = Nix list concat, deepmerge append, mkAfter; MERGE = dict merge / SMP merge; SKIP = deepmerge `use_existing` / Nix `mkDefault` (yields to anything else). Priority = Nix mkOverride; ordering = mkOrder.
- Key structural difference: in Nix/SMP the merge strategy lives on the **schema (field type)**, and definitions only carry **priority/order**. The proposed design puts strategy on each **template's field**. Consequence: two templates can declare incompatible strategies for same field (T1 APPEND prompt, T2 REPLACE prompt) — result depends on order. Nix avoids this class of ambiguity; conflicting equal-priority unique values are a hard error, not silent last-wins.
- Hydra/Helm-style "last wins" is the simplest model and the one most users already expect; per-template SKIP is equivalent to "apply only if unset" (deepmerge `use_existing`, Nix `mkDefault`).

### Gaps
- Not fetched this session (training knowledge; stable but unverified here): RFC 7396 JSON Merge Patch (objects recurse, `null` deletes, arrays always replaced — no append); RFC 6902 JSON Patch (explicit add/remove/replace ops, positional); Helm values layering (`-f` files later win, maps deep-merged, lists replaced, `null` deletes key); CUE (unification — commutative, order-independent, conflicts are errors, defaults via `*`); Jsonnet (`+:` field-level append/merge on object inheritance, `super`); Spring profiles (later profile property sources win, no list append). Verify before quoting.

## Q3. Known pitfalls of layered prompt composition

### Takeaway
Evidence exists (2026) that concatenated prompt modules interfere with each other even without logical dependency; interference is invisible to per-module testing. Order sensitivity of prompt components is independently documented. Implication: composition must be tested on the *effective* prompt, and merge rules cannot guarantee behavioural isolation.

### Cited Findings
- "Instruction Bleed" (Lin, Liu; arXiv 2606.26356, 2026-06-24): defines compositional behavioural leakage — editing one prompt module changes behaviour of others via shared self-attention context. Deployed job-evaluation agent (Claude Sonnet 4.6), 144 trials, Cohen's d = 0.63 (CI excludes 0) for content perturbation; zero decision flips (sub-threshold). Recommends cross-module interference measurement as required eval. Single small study; preprint, not peer-reviewed. — [arXiv 2606.26356](https://arxiv.org/abs/2606.26356)
- Search summary of same paper claims formatting channels (headings, lists, whitespace, section order) examined; fetched abstract says only content channel showed detectable effect. Treat formatting-channel claim as unsupported. — [arXiv PDF](https://arxiv.org/pdf/2606.26356)
- PromptPrism: ordering-sensitivity analysis repositioning instruction/question/few-shot components at start/middle/end. — [arXiv 2505.12592](https://arxiv.org/pdf/2505.12592) (from search snippet; not fetched)
- Modular Prompt Optimization: prompts as fixed-schema sections, section-local textual gradients. Supports schema-first (named sections) over free concatenation. — [arXiv 2601.04055](https://arxiv.org/html/2601.04055) (snippet only)
- Claude Code warns when combined subagent descriptions exceed 15,000 tokens — practical evidence of bloat from additive composition. — [Claude Code subagents](https://code.claude.com/docs/en/sub-agents)

### Inferences
- Pitfalls specific to proposed design:
  - Order sensitivity x2: merge order (which rule wins) AND token order in final prompt (APPEND position affects model behaviour). Needs explicit ordering (Nix mkOrder-like) separate from priority.
  - Conflicting instructions: "error-handler" says "fail fast", "code-reviewer" says "be exhaustive" — merge rules can't detect semantic conflicts. Only eval can.
  - Bloat: APPEND on prompt is the default path; N templates -> linear growth; prompt-cache busting if order varies per instance.
  - Scalar fields (temperature, model) under REPLACE silently last-wins; "prompt-optimizer" setting temperature 0.2 and "creative" 0.9 — no error. Nix-style equal-priority conflict = error is safer.
  - Testability: combinatorial explosion (k templates -> 2^k subsets x orderings). Need: materialize + snapshot effective config, provenance per field (which template set it), eval on effective agent.
  - Model-specific fragments: a prompt fragment tuned for model A appended after a later template REPLACEs model to B.

### Gaps
- No controlled benchmark found comparing merged-prompt strategies (append vs sectioned vs replace) on task success.
- "How many instructions can LLMs follow" style instruction-density degradation studies not fetched this session.

## Q4. Mixins/traits or Nix-style priorities vs per-template merge rules

### Takeaway
Nix-style (strategy on schema, priority/order on definitions, equal-priority scalar conflict = error) is the better default. Per-template merge rules add flexibility few users need and create order-dependent ambiguity. Keep an escape hatch (per-definition `force`/`default`, per-field `replace` directive like SMP `$patch: replace`) rather than a full 4-way strategy per template field. Confidence: medium — reasoning from config-tooling track record, no agent-specific eval evidence.

### Cited Findings
- Nix: priority numeric (lower wins), ordering numeric, merge function owned by option type; equal-priority unique conflicts error. — [nixpkgs lib/modules.nix](https://github.com/NixOS/nixpkgs/blob/master/lib/modules.nix); [NixOS manual](https://nixos.org/manual/nixos/stable/#sec-option-definitions)
- SMP: default strategy from schema (`patchStrategy`), per-document override via `$patch` directive. — [SMP design doc](https://github.com/kubernetes/community/blob/master/contributors/devel/sig-api-machinery/strategic-merge-patch.md)
- Hydra `_self_` shows even simple last-wins needs explicit position control. — [Hydra Defaults List](https://hydra.cc/docs/advanced/defaults_list/)
- Claude Code in practice: hardcoded per-field semantics (tools allow/deny, skills additive, model inherit/replace) with no user-declared strategies. — [Claude Code subagents](https://code.claude.com/docs/en/sub-agents)

### Inferences
- Per-template merge rules — better: explicit, template author states intent ("I replace the prompt"); easy mental model per template; supports SKIP (defaults-only templates).
- Per-template merge rules — worse: strategy for same field can differ between templates -> order-dependent, non-associative result; hard to reason about 3+ templates; author of template can't know what else is applied; "priority" + "order" + "strategy" = three interacting knobs per field.
- Nix-style — better: field type fixes strategy once (prompt=ordered list of sections, tools=set union with deny, model/temperature=scalar with priority, memory=scalar). Templates only say priority (`default`/normal/`force`) and order (`before`/`after`). Result order-independent except where order is explicit. Conflicts surface as errors. Proven at scale (NixOS).
- Nix-style — worse: steeper concept; debugging priority (Nix users struggle with `mkForce` sprawl — training knowledge, anecdotal); needs schema per field (fine: agent schema is small and fixed).
- Mixins/traits (e.g. Scala linearization, Jsonnet `super`) — orders composition deterministically and allows `super`-style "extend parent prompt", but still order-dependent; adds little over Nix model for data-only config. Traits' conflict-requires-explicit-resolution rule (Squeak/Rust traits) matches Nix's error-on-conflict — worth copying.
- Recommendation for AgentStack: (1) strategy on schema per field type; (2) templates carry optional priority (int, Nix-like defaults) and order for list-valued fields; (3) equal-priority scalar conflict = validation error; (4) prompt as named sections (not raw string APPEND) so templates can target sections (replace `## Error handling` section) — aligns with MPO section-local model and limits bleed; (5) materialize effective config with per-field provenance + snapshot tests + eval on composed agent.

### Gaps
- No empirical user study comparing per-template strategy vs schema-owned strategy usability.
- No evidence found of any agent framework adopting Nix-style priorities; unknown if users of agent tools would accept that complexity.
