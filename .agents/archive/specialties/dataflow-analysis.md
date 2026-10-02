---
applies-to: data/rules/**/*.yaml,rules/*.yaml,**/*Taint*.cs,**/*Dataflow*.cs
use-when: Designing or reviewing a taint/dataflow analysis rule —
  source/sink/sanitizer modeling, or any rule with scripts:[dataflow].
category: domain
priority: 5
merge: append
---

# Dataflow analysis — specialty

Guidance for taint/dataflow rule modeling in this codebase's YAML rule schema. Layers on top of `schema-design.md` (nesting/nomenclature rules) and the base role process — doesn't replace either.

## Why source/sink/sanitizer are three separate concepts, not one

Matches CodeQL/Semgrep/Fortify/Checkmarx taint-analysis convention — don't collapse these into fewer fields, and don't add a fourth without checking it isn't a sub-case of one of these three:

- **Source** — where untrusted data enters (HTTP request, environment, file read, deserialized payload).
- **Sink** — where tainted data is consumed dangerously (SQL execution, command execution, HTML output without encoding).
- **Sanitizer** — a point that breaks the taint chain (parameterization, encoding, validation with a provable allow-list).

A finding requires source-to-sink reachability with no intervening sanitizer on that path — the three fields aren't independent lists checked in isolation, they define a graph reachability question.

## Structure: hierarchical, not flat

Flat `taint_sources: [string]` loses two things a rule author and a downstream consumer both need: (1) which *kind* of source/sink this is (so findings can roll up by vulnerability class, e.g. "how many SQL-injection findings this run" vs. "how many command-injection findings"), and (2) grouping of the multiple concrete API members that all belong to the same kind.

Model as a nested `dataflow.taint` block, each of sources/sinks/sanitizers as a list of `{ kind, members }` groups, not a flat string list:

```yaml
dataflow:
  taint:
    sources:
      - kind: http-request
        members: [query, form, body, headers, cookies]
      - kind: environment
        members: [env, args]
      - kind: file
        members: [file-read]
    sinks:
      - kind: sql-execution
        members: [ExecuteNonQuery, ExecuteScalar, ExecuteReader]
      - kind: command-execution
        members: [Process.Start]
      - kind: html-output
        members: [Response.Write]
    sanitizers:
      - kind: parameterization
        members: [SqlParameter, DbCommand.Parameters]
      - kind: encoding
        members: [HtmlEncode, UrlEncode]
```

## `kind` vocabulary: freeform, not enum

Per `schema-design.md`'s enum-vs-value-object guidance and CLAUDE.md's no-enums-for-domain-concepts rule: `kind` is a freeform string, same treatment as the existing `tags:` field — not a closed C# enum. Maintain a recommended-but-not-closed vocabulary list in the schema doc (`sql-execution`, `command-execution`, `html-output`, `path-traversal`, `deserialization`, ...) so rollup-by-category stays meaningful without blocking a rule author from introducing a new `kind` for a genuinely new vulnerability class without a code change.

## Migration note

This is a breaking structural change from the flat three-key form still documented in `docs/architecture/rule-taxonomy-schema.md` as of the last schema-doc edit — that doc's §2/§3 need updating to this hierarchical form before it's treated as current. Flag `docs/architecture/rule-taxonomy-schema.md`'s dataflow section as stale until reconciled with this file.
