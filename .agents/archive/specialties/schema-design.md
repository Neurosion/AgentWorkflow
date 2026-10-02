---
applies-to: data/rules/**,rules/**,**/*.yaml,**/*Dto.cs,docs/architecture/*schema*.md
use-when: Designing or reviewing a YAML/JSON schema, a DTO shape consuming one,
  or a taxonomy/classification axis (severity, confidence, category-style
  fields).
category: domain
priority: 5
merge: append
---

# Schema design — specialty

Guidance for designing schemas (YAML rule definitions, DTOs, taxonomy axes) in this codebase. Layers on top of the base role process (`Agents/architect.md` for planning, `Agents/dev.md` for implementation) — doesn't replace it.

## Axis design

- Before adding a new classification field, check whether it's genuinely a new axis or a re-expression of one that already exists (see `docs/architecture/rule-taxonomy-schema.md` for the worked example: a proposed `kind` axis fully dissolved into a float `confidence` threshold cut once confidence stopped being a named enum).
- An axis measuring "can we verify this fact" (confidence) and an axis measuring "how bad is this fact" (severity) are independent — don't conflate them into one field, and don't let one silently gate the other's authored value.
- Prefer a derived/computed value over a stored one whenever the stored value is fully determined by an existing field plus a threshold — don't add a DTO field, an enum, or authoring burden for something a projection at the export/read boundary already covers.

## Enum vs. value object vs. raw scalar

Per CLAUDE.md's no-enums-for-domain-concepts rule, in priority order:

1. **Raw scalar (double, string) when the concept is continuous or the "buckets" are only ever used as a display/threshold projection.** Reference: `MatchConfidence`-adjacent decision — this codebase settled on `double Confidence` (0.0–1.0) over a `Low/Medium/High/Certain` enum specifically so stats can roll up without requiring rule authors to pick discrete buckets. See `src/Equivalence/CodeAnalyzer.Equivalence.Application/Matching/MatchConfidence.cs` for the pattern of deriving named buckets (`Strong`/`Weak`/`Ambiguous`) only at a decision boundary relative to a configured threshold — never stored as the source-of-truth value.
2. **Value object (sealed record with static instances) when the concept is genuinely discrete and closed, but still domain-meaningful enough that a bare string/int would lose type safety** — e.g. `ConfidenceLevel` (PenTest context), `MatchConfidence`.
3. **Enum: avoid for domain concepts.** Acceptable only for genuinely non-domain, closed technical sets (wire-format discriminators, etc.) — if in doubt, it's probably domain, use (1) or (2).

## Per-item ceilings vs. global config

Don't conflate a per-item authored ceiling (e.g. `max_confidence` — a rule's own declared limit on what its detection technique can honestly claim) with a system-wide configurable threshold (e.g. `FailConfidenceThreshold` — an export-policy knob via `IOptionsMonitor<T>`). Different lifecycle, different owner, different enforcement:
- Per-item ceiling: fixed at authoring time, enforced by a validator (clamp + warn, not silent drop, not silent pass-through) — never itself "configurable" in the tuning sense.
- Global threshold: tunable at runtime, drives a boundary projection (e.g. SARIF `kind` fail/review split), bound via `IOptionsMonitor<T>` per this repo's mandated configuration pattern.

## Nesting flat sibling fields

Three or more top-level YAML keys that only ever apply together and only for one mode of the rule (e.g. `taint_sources`/`taint_sinks`/`taint_sanitizers`, only meaningful when `scripts: [dataflow]`) belong nested under one parent key, not left as flat top-level siblings — groups the "only valid together" relationship structurally instead of leaving it implicit in documentation. See `dataflow-analysis.md` for the taint-specific hierarchy this produces.

## Singular/plural property collapse

Don't model "one or many" as two properties (`Language`/`Languages`, `Script`/`Scripts`) kept in sync by hand. Use a scalar-or-array union at the deserialization boundary (a custom `IYamlTypeConverter` for YamlDotNet, matching the standard JSON-Schema `oneOf: [string, array]` idiom) so a single plural property accepts either spelling. Flagged, not yet applied, in `YamlAnalysisRuleDto.cs` (`Language`/`Languages`, `Script`/`Scripts`, `Query`/`Queries`) — apply this pattern when doing that refactor, and check any new schema field for the same anti-pattern before it ships.

## Validator behavior on out-of-spec values

Default posture (confirmed via `max_confidence` design): clamp to the nearest valid bound and emit a warning, never silently drop the record and never silently pass the out-of-spec value through uncorrected. Applies to any schema-enforced ceiling/floor, not just confidence.
