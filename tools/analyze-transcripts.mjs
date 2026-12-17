#!/usr/bin/env node
// Per-tool context cost of workflow MCP calls across Claude Code transcripts.
// Usage: node tools/analyze-transcripts.mjs <transcriptDir> [--prefix mcp__workflow__] [--top 15] [--since 2026-10-17]
// tokens ~= chars/4. carry = result tokens x assistant turns remaining in that transcript
// (how much a result "sticks"; upper bound, ignores compaction/caching discounts).
import { createReadStream, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';

const args = process.argv.slice(2);
const root = args[0];
const opt = (n, d) => { const i = args.indexOf(n); return i < 0 ? d : args[i + 1]; };
const prefix = opt('--prefix', 'mcp__workflow__');
const top = +opt('--top', 15);
const since = opt('--since', ''); // ISO date; ignore results before it

const files = [];
(function walk(d) {
  for (const e of readdirSync(d)) {
    const p = join(d, e);
    statSync(p).isDirectory() ? walk(p) : p.endsWith('.jsonl') && files.push(p);
  }
})(root);

const text = c => typeof c === 'string' ? c
  : Array.isArray(c) ? c.map(x => x.text ?? '').join('') : JSON.stringify(c ?? '');
const tok = s => Math.ceil(s.length / 4);

const stat = {};      // tool -> aggregates
const dup = {};       // tool -> repeated identical calls within a transcript
const stageCtx = {};  // get_context stage -> aggregates
const bump = (o, k) => (o[k] ??= { calls: 0, inTok: 0, outTok: 0, carry: 0, errors: 0, max: 0 });
let allResultTok = 0, wfResultTok = 0, sessions = 0;

for (const f of files) {
  const calls = new Map(); // tool_use id -> {name,input,turn,key}
  const seen = new Set();
  const results = [];
  let turn = 0;
  const rl = createInterface({ input: createReadStream(f, { encoding: 'utf8' }) });
  for await (const line of rl) {
    let m; try { m = JSON.parse(line); } catch { continue; }
    const c = m.message?.content;
    if (!Array.isArray(c)) continue;
    if (m.type === 'assistant') turn++;
    for (const b of c) {
      if (b.type === 'tool_use' && b.name.startsWith(prefix)) {
        calls.set(b.id, { name: b.name.slice(prefix.length), input: b.input, turn, key: b.name + JSON.stringify(b.input) });
      } else if (b.type === 'tool_result') {
        if (since && (m.timestamp ?? '') < since) continue;
        const t = tok(text(b.content));
        allResultTok += t;
        const call = calls.get(b.tool_use_id);
        if (call) results.push({ call, t, err: !!b.is_error, body: text(b.content) });
      }
    }
  }
  if (calls.size) sessions++;
  for (const { call, t, err, body } of results) {
    wfResultTok += t;
    const keys = [bump(stat, call.name)];
    if (call.name === 'get_context') keys.push(bump(stageCtx, call.input?.stage ?? '(none)'));
    for (const s of keys) {
      s.calls++; s.inTok += tok(JSON.stringify(call.input)); s.outTok += t;
      s.carry += t * Math.max(0, turn - call.turn); s.max = Math.max(s.max, t);
      if (err || /"violations"\s*:\s*\[\s*\{/.test(body)) s.errors++;
    }
    if (seen.has(call.key)) (dup[call.name] ??= { n: 0, tok: 0 }, dup[call.name].n++, dup[call.name].tok += t);
    seen.add(call.key);
  }
}

const rows = o => Object.entries(o).map(([k, s]) => ({
  name: k, calls: s.calls, avgOut: Math.round(s.outTok / s.calls), maxOut: s.max,
  totOut: s.outTok, carryM: +(s.carry / 1e6).toFixed(2), errPct: +(100 * s.errors / s.calls).toFixed(1),
  dupN: dup[k]?.n ?? 0, dupTok: dup[k]?.tok ?? 0,
})).sort((a, b) => b.carryM - a.carryM);

console.log(`files=${files.length} sessionsWithWorkflowCalls=${sessions}`);
console.log(`workflow results = ${wfResultTok} tok of ${allResultTok} all tool results (${(100 * wfResultTok / allResultTok).toFixed(1)}%)`);
console.log('\nper tool (sorted by carry = tok x turns-remaining, millions):');
console.table(rows(stat).slice(0, top));
console.log('\nget_context by stage:');
console.table(rows(stageCtx).slice(0, top));
