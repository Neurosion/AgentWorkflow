#!/usr/bin/env node
// Billed token usage + fixed per-spawn overhead across Claude Code transcripts.
// Usage: node tools/analyze-usage.mjs <transcriptDir> [--since 2026-10-17] [--top 12]
//        [--w-in 1] [--w-cw 1.25] [--w-cr 0.1] [--w-out 5] [--short 5]
// Data: assistant message.usage (deduped by message.id; streaming repeats the line),
// api-request-shape (system + tools), api-request-blob (first-turn messages), *.meta.json (agentType).
// Days are UTC. tokens ~= chars/4 for composition (calibrated against real first-turn tokens in output).
// Weights are ASSUMPTIONS (relative price per token), not billing data.
import { createReadStream, readdirSync, statSync, readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';

const args = process.argv.slice(2);
const root = args[0];
if (!root) { console.error('usage: analyze-usage.mjs <transcriptDir> [--since date]'); process.exit(1); }
const opt = (n, d) => { const i = args.indexOf(n); return i < 0 ? d : args[i + 1]; };
const since = opt('--since', '');
const top = +opt('--top', 12);
const SHORT = +opt('--short', 5);
const W = { in: +opt('--w-in', 1), cw: +opt('--w-cw', 1.25), cr: +opt('--w-cr', 0.1), out: +opt('--w-out', 5) };

const files = [];
(function walk(d) {
  for (const e of readdirSync(d)) {
    const p = join(d, e);
    statSync(p).isDirectory() ? walk(p) : p.endsWith('.jsonl') && files.push(p);
  }
})(root);

const inWin = ts => !since || (ts ?? '') >= since;
const day = ts => (ts ?? '').slice(0, 10);
const tk = c => Math.ceil(c / 4);
const ctxOf = u => u.in + u.cw + u.cr;
const wcost = u => u.in * W.in + u.cw * W.cw + u.cr * W.cr + u.out * W.out;
const zero = () => ({ in: 0, cw: 0, cr: 0, out: 0, turns: 0 });
const add = (a, u) => { a.in += u.in; a.cw += u.cw; a.cr += u.cr; a.out += u.out; a.turns += u.turns ?? 1; return a; };
const pct = (arr, p) => { if (!arr.length) return 0; const s = [...arr].sort((a, b) => a - b); return s[Math.min(s.length - 1, Math.floor(p * s.length))]; };
const sum = a => a.reduce((x, y) => x + y, 0);
const f = n => Math.abs(n) >= 1e6 ? (n / 1e6).toFixed(2) + 'M' : Math.abs(n) >= 1e3 ? (n / 1e3).toFixed(1) + 'k' : String(Math.round(n));
const p1 = n => (100 * n).toFixed(1) + '%';
function table(head, rows) {
  const all = [head, ...rows].map(r => r.map(String));
  const w = head.map((_, i) => Math.max(...all.map(r => (r[i] ?? '').length)));
  const line = r => '| ' + r.map((c, i) => i === 0 ? c.padEnd(w[i]) : c.padStart(w[i])).join(' | ') + ' |';
  console.log(line(all[0])); console.log('|' + w.map(x => '-'.repeat(x + 2)).join('|') + '|');
  all.slice(1).forEach(r => console.log(line(r)));
}

// ---- first-turn block classification (text of first-request user/system blobs) ----
const REM = /<system-reminder>([\s\S]*?)<\/system-reminder>/g;
function classify(t) {
  const h = t.slice(0, 400);
  if (/^SubagentStart hook additional context/.test(h)) return 'hook:SubagentStart context';
  if (/^SessionStart hook additional context/.test(h)) return 'hook:SessionStart context';
  if (/hook additional context/.test(h)) return 'hook:other context';
  if (/^\s*The following skills are available/.test(h) || /skills are available for use with the Skill tool/.test(h)) return 'skill listing';
  if (/Available agent types/.test(h)) return 'agent-type listing';
  if (/deferred tools are now available/.test(h)) return 'deferred-tool names';
  if (/^# MCP Server Instructions/.test(h)) return 'MCP server instructions';
  if (/following you can use the following context|As you answer the user's questions/.test(h)) return 'session context (userEmail/gitStatus)';
  if (/^# Environment|primary working directory/i.test(h)) return 'environment';
  if (/^Attribution for git commits|^Today's date/.test(h)) return 'misc reminder';
  if (/^<total_tokens>/.test(h)) return 'total_tokens';
  return null;
}
function claudeMdParts(t) { // split "Contents of <path> (...):" sections
  const re = /Contents of (.+?) \(([^)]*)\)/g; const idx = []; let m;
  while ((m = re.exec(t))) idx.push({ i: m.index, path: m[1], kind: m[2] });
  if (!idx.length) return [['CLAUDE.md preamble', t.length]];
  const out = [['CLAUDE.md preamble', idx[0].i]];
  idx.forEach((x, k) => {
    const end = k + 1 < idx.length ? idx[k + 1].i : t.length;
    const base = x.path.replace(/\\/g, '/').split('/').slice(-3).join('/');
    const scope = /auto-memory/.test(x.kind) ? 'auto-memory' : /user's private global/.test(x.kind) ? 'global' : /project/.test(x.kind) ? 'project' : x.kind.slice(0, 20);
    out.push([`CLAUDE.md ${scope}: ${base}`, end - x.i]);
  });
  return out;
}
const MARKS = [
  [/(^|\n)(Subagent|Session)Start hook additional context/, 'hook context'],
  [/\n# Environment/, 'environment'],
  [/\nYou are powered by the model/, 'environment'],
  [/\nThe following skills are available/, 'skill listing'],
  [/\nAvailable agent types/, 'agent-type listing'],
  [/\nThe following deferred tools/, 'deferred-tool names'],
  [/(^|\n)# MCP Server Instructions/, 'MCP server instructions'],
  [/\nToday's date/, 'misc reminder'],
];
function segment(t) { // split a non-reminder text at known section markers
  const cuts = [];
  for (const [re, label] of MARKS) { const m = re.exec(t); if (m) cuts.push([m.index, label === 'hook context' ? (/Session/.test(m[0]) ? 'hook:SessionStart context' : 'hook:SubagentStart context') : label]); }
  cuts.sort((x, y) => x[0] - y[0]);
  const out = []; let pos = 0, cur = classify(t) ?? 'first prompt/other text';
  for (const [i, label] of cuts) { if (i > pos) out.push([cur, i - pos]); pos = i; cur = label; }
  out.push([cur, t.length - pos]); return out;
}
function composeBlobs(texts) {
  const c = {};
  const put = (k, n) => { if (n > 0) c[k] = (c[k] ?? 0) + n; };
  for (const t of texts) {
    let rest = t; const rems = [...t.matchAll(REM)];
    for (const r of rems) {
      const inner = r[1]; rest = rest.replace(r[0], '');
      if (/Codebase and user instructions/.test(inner.slice(0, 300))) claudeMdParts(inner).forEach(([k, n]) => put(k, n));
      else put(classify(inner) ?? 'other reminder', r[0].length);
    }
    if (rest.trim()) segment(rest.trim()).forEach(([k, n]) => put(k, n));
  }
  return c;
}

// ---- parse ----
const runs = [];   // one per transcript with >=1 assistant turn
const msgs = [];   // deduped assistant messages {ts, kind, type, u}
let skippedResumed = 0;
for (const fp of files) {
  const isSub = /[\\/]subagents[\\/]/.test(fp);
  let agentType = '';
  if (isSub) {
    const mp = fp.replace(/\.jsonl$/, '.meta.json');
    if (existsSync(mp)) try { agentType = JSON.parse(readFileSync(mp, 'utf8')).agentType ?? ''; } catch { /* ignore */ }
  }
  const byId = new Map(); const order = [];
  let shape = null, firstSeen = false, resumed = false, firstPrompt = '';
  const blobTexts = [];
  const rl = createInterface({ input: createReadStream(fp, { encoding: 'utf8' }), crlfDelay: Infinity });
  for await (const line of rl) {
    if (firstSeen && !line.includes('"type":"assistant"')) continue;
    let m; try { m = JSON.parse(line); } catch { continue; }
    if (m.type === 'assistant') {
      const u = m.message?.usage; const id = m.message?.id ?? m.uuid;
      if (!u || m.message?.model === '<synthetic>') continue;
      firstSeen = true;
      const rec = { ts: m.timestamp, u: { in: u.input_tokens ?? 0, cw: u.cache_creation_input_tokens ?? 0, cr: u.cache_read_input_tokens ?? 0, out: u.output_tokens ?? 0 } };
      if (!byId.has(id)) order.push(id);
      byId.set(id, rec); // last wins (final output_tokens)
    } else if (firstSeen) continue;
    else if (m.type === 'api-request-shape' && !shape) shape = m.shape;
    else if (m.type === 'api-request-blob') {
      const role = m.message?.role; const c = m.message?.content;
      if (role === 'assistant') resumed = true;
      else if (Array.isArray(c)) blobTexts.push(...c.filter(b => b.type === 'text').map(b => b.text ?? ''));
      else if (typeof c === 'string') blobTexts.push(c);
    } else if (m.type === 'user' && !firstPrompt && typeof m.message?.content === 'string') firstPrompt = m.message.content;
  }
  if (!order.length) continue;
  const turns = order.map(id => byId.get(id));
  for (const t of turns) msgs.push({ ts: t.ts, kind: isSub ? 'sub' : 'main', u: t.u });
  const first = turns[0];
  if (!inWin(first.ts)) continue;
  if (resumed) skippedResumed++;
  let sys = 0, tools = 0, toolList = [];
  if (shape) {
    sys = JSON.stringify(shape.system ?? '').length;
    tools = JSON.stringify(shape.tools ?? '').length;
    toolList = (shape.tools ?? []).map(t => [t.name, JSON.stringify(t).length]);
  }
  const comp = shape || blobTexts.length ? composeBlobs(blobTexts) : null;
  runs.push({
    fp, kind: isSub ? 'sub' : 'main', type: agentType || (isSub ? 'p:' + firstPrompt.slice(0, 30) : ''), ts: first.ts, resumed,
    first: ctxOf(first.u), firstU: first.u, turns: turns.length,
    total: turns.reduce((a, t) => add(a, t.u), zero()),
    last: ctxOf(turns[turns.length - 1].u), ctxSum: sum(turns.map(t => ctxOf(t.u))),
    sys, tools, toolList, comp,
  });
}

console.log(`# usage report | dir=${root} | since=${since || 'ALL'} | files=${files.length} | runs=${runs.length} (main ${runs.filter(r => r.kind === 'main').length}, sub ${runs.filter(r => r.kind === 'sub').length}) | resumed-main(excluded from composition)=${skippedResumed}`);
console.log(`weights (ASSUMED relative price/token): input ${W.in}, cache_write ${W.cw}, cache_read ${W.cr}, output ${W.out}. Days UTC.\n`);

// ---- 1. totals + per day ----
const W_ = msgs.filter(m => inWin(m.ts));
const tot = { all: zero(), main: zero(), sub: zero() };
const perDay = {};
for (const m of W_) {
  add(tot.all, m.u); add(tot[m.kind], m.u);
  const d = (perDay[day(m.ts)] ??= { all: zero(), main: zero(), sub: zero() });
  add(d.all, m.u); add(d[m.kind], m.u);
}
const hit = a => ctxOf(a) ? a.cr / ctxOf(a) : 0;
console.log('## 1. Totals (deduped assistant turns)');
table(['scope', 'turns', 'input', 'cache_create', 'cache_read', 'output', 'hit ratio', 'share of ctx'],
  ['all', 'main', 'sub'].map(k => [k, f(tot[k].turns), f(tot[k].in), f(tot[k].cw), f(tot[k].cr), f(tot[k].out), p1(hit(tot[k])), p1(ctxOf(tot[k]) / (ctxOf(tot.all) || 1))]));
console.log('\nPer day:');
const days = Object.keys(perDay).sort();
table(['day', 'turns', 'input', 'cache_create', 'cache_read', 'output', 'hit', 'sub ctx share', 'main hit', 'sub hit'],
  days.map(d => { const x = perDay[d]; return [d, f(x.all.turns), f(x.all.in), f(x.all.cw), f(x.all.cr), f(x.all.out), p1(hit(x.all)), p1(ctxOf(x.sub) / (ctxOf(x.all) || 1)), p1(hit(x.main)), p1(hit(x.sub))]; }));

// ---- 2. first-turn overhead ----
const grp = (rs) => { const v = rs.map(r => r.first); return [rs.length, f(pct(v, .5)), f(pct(v, .9)), f(Math.max(0, ...v)), f(sum(v))]; };
const main = runs.filter(r => r.kind === 'main'), sub = runs.filter(r => r.kind === 'sub');
console.log('\n## 2. First-turn context (input+cache_create+cache_read of first assistant msg) = fixed overhead');
table(['scope', 'n', 'p50', 'p90', 'max', 'sum'], [['main', ...grp(main)], ['sub', ...grp(sub)], ['all', ...grp(runs)]]);
const ovAll = sum(runs.map(r => r.first));
console.log(`overhead share of all ctx (every turn counted, window): ${p1(ovAll / (ctxOf(tot.all) || 1))}  [sum first-turn ctx ${f(ovAll)} / total ctx ${f(ctxOf(tot.all))}]`);
console.log(`  sub only: ${p1(sum(sub.map(r => r.first)) / (ctxOf(tot.sub) || 1))} of sub ctx; main only: ${p1(sum(main.map(r => r.first)) / (ctxOf(tot.main) || 1))} of main ctx`);
console.log(`  NB first turn of a main session can include cache-read of a resumed/prior prefix; sub first turns include cross-agent shared-prefix cache hits.`);
console.log('\nPer day (first turns):');
const dd = {}; runs.forEach(r => (dd[day(r.ts)] ??= []).push(r));
table(['day', 'main n', 'main p50', 'main p90', 'main max', 'sub n', 'sub p50', 'sub p90', 'sub max', 'sum overhead'],
  Object.keys(dd).sort().map(d => {
    const m = dd[d].filter(r => r.kind === 'main').map(r => r.first), s = dd[d].filter(r => r.kind === 'sub').map(r => r.first);
    return [d, m.length, f(pct(m, .5)), f(pct(m, .9)), f(Math.max(0, ...m)), s.length, f(pct(s, .5)), f(pct(s, .9)), f(Math.max(0, ...s)), f(sum(m) + sum(s))];
  }));
console.log('\nPer subagent type:');
const ty = {}; sub.forEach(r => (ty[r.type] ??= []).push(r));
table(['type', 'n', 'p50 first', 'p90 first', 'max first', 'sum overhead', 'avg turns', 'short runs'],
  Object.entries(ty).sort((a, b) => sum(b[1].map(r => r.first)) - sum(a[1].map(r => r.first))).slice(0, top).map(([k, rs]) => {
    const v = rs.map(r => r.first); return [k, rs.length, f(pct(v, .5)), f(pct(v, .9)), f(Math.max(...v)), f(sum(v)), (sum(rs.map(r => r.turns)) / rs.length).toFixed(1), p1(rs.filter(r => r.turns <= SHORT).length / rs.length)];
  }));

// ---- 3. cost proxy ----
console.log('\n## 3. Cost proxy (weighted tokens; ASSUMED weights, relative to input=1)');
const bucketRow = (d, a) => { const b = { input: a.in * W.in, cache_write: a.cw * W.cw, cache_read: a.cr * W.cr, output: a.out * W.out }; const t = sum(Object.values(b)); const dom = Object.entries(b).sort((x, y) => y[1] - x[1])[0]; return [d, f(t), p1(b.input / t), p1(b.cache_write / t), p1(b.cache_read / t), p1(b.output / t), dom[0]]; };
table(['day', 'weighted', 'input', 'cache_write', 'cache_read', 'output', 'dominant'],
  [...days.map(d => bucketRow(d, perDay[d].all)), bucketRow('TOTAL', tot.all), bucketRow('main', tot.main), bucketRow('sub', tot.sub)]);
const ovW = sum(runs.map(r => r.firstU.in * W.in + r.firstU.cw * W.cw + r.firstU.cr * W.cr));
const ovRecur = sum(runs.map(r => r.first * Math.max(0, r.turns - 1) * W.cr));
const totW = wcost(tot.all);
console.log(`overhead-attributable weighted cost = first-turn actual (${f(ovW)}) + prefix re-read on later turns at cache_read weight (${f(ovRecur)}) = ${f(ovW + ovRecur)} = ${p1((ovW + ovRecur) / (totW || 1))} of ${f(totW)} total weighted`);

// ---- 4. per subagent run ----
console.log(`\n## 4. Per-subagent-run (short = turns <= ${SHORT})`);
const turnsV = sub.map(r => r.turns);
table(['metric', 'p50', 'p90', 'max', 'mean'], [
  ['turns', pct(turnsV, .5), pct(turnsV, .9), Math.max(0, ...turnsV), (sum(turnsV) / (sub.length || 1)).toFixed(1)],
  ['ctx growth (last-first)', ...[.5, .9].map(p => f(pct(sub.map(r => r.last - r.first), p))), f(Math.max(0, ...sub.map(r => r.last - r.first))), f(sum(sub.map(r => r.last - r.first)) / (sub.length || 1))],
  ['output tokens/run', ...[.5, .9].map(p => f(pct(sub.map(r => r.total.out), p))), f(Math.max(0, ...sub.map(r => r.total.out))), f(sum(sub.map(r => r.total.out)) / (sub.length || 1))],
]);
const prefixShare = rs => sum(rs.map(r => Math.min(r.first * r.turns, r.ctxSum))) / (sum(rs.map(r => r.ctxSum)) || 1);
const sh = sub.filter(r => r.turns <= SHORT), lg = sub.filter(r => r.turns > SHORT);
table(['class', 'runs', 'share of runs', 'sum ctx', 'prefix share of own ctx*', 'weighted cost', 'share of sub wcost'], [
  ['short', sh.length, p1(sh.length / (sub.length || 1)), f(sum(sh.map(r => r.ctxSum))), p1(prefixShare(sh)), f(sum(sh.map(r => wcost(r.total)))), p1(sum(sh.map(r => wcost(r.total))) / (wcost(tot.sub) || 1))],
  ['long', lg.length, p1(lg.length / (sub.length || 1)), f(sum(lg.map(r => r.ctxSum))), p1(prefixShare(lg)), f(sum(lg.map(r => wcost(r.total)))), p1(sum(lg.map(r => wcost(r.total))) / (wcost(tot.sub) || 1))],
]);
console.log('* prefix share = first-turn ctx x turns / sum of ctx over turns (how much of each run\'s input is the fixed prefix).');
const t1 = sub.filter(r => r.turns === 1).length;
console.log(`single-turn sub runs: ${t1}`);

// ---- 5. composition ----
console.log('\n## 5. First-turn overhead composition (chars; ~tok = chars/4)');
const withShape = runs.filter(r => r.sys && !r.resumed);
function compTable(rs, label) {
  if (!rs.length) { console.log(`(${label}: no data)`); return null; }
  const agg = {};
  const bump = (k, n) => { (agg[k] ??= { n: 0, ch: 0 }).n++; agg[k].ch += n; };
  rs.forEach(r => {
    bump('system prompt', r.sys);
    const mcp = {}; let builtin = 0;
    r.toolList.forEach(([n, c]) => { const m = /^mcp__([^_]+(?:_[^_]+)*?)__/.exec(n); if (m) mcp[m[1]] = (mcp[m[1]] ?? 0) + c; else builtin += c; });
    bump('tools: built-in', builtin); Object.entries(mcp).forEach(([s, c]) => bump(`tools: mcp ${s}`, c));
    Object.entries(r.comp ?? {}).forEach(([k, c]) => bump(k, c));
  });
  const n = rs.length;
  const totalCh = sum(Object.values(agg).map(a => a.ch)) / n;
  const real = sum(rs.map(r => r.first)) / n;
  console.log(`\n${label}: n=${n}, avg est ${f(tk(totalCh))} tok (chars/4) vs real first-turn avg ${f(real)} tok -> real/est = ${(real / tk(totalCh)).toFixed(2)} (tools JSON/est ratios vary; treat shares as approximate)`);
  table(['component', 'present in', 'avg chars (when present)', '~tok/spawn (avg over all)', 'share of est'],
    Object.entries(agg).sort((a, b) => b[1].ch - a[1].ch).slice(0, top + 8).map(([k, a]) => [k, p1(a.n / n), f(a.ch / a.n), f(tk(a.ch / n)), p1((a.ch / n) / totalCh)]));
  return { agg, n };
}
const subC = compTable(withShape.filter(r => r.kind === 'sub'), 'SUBAGENTS (all types)');
compTable(withShape.filter(r => r.kind === 'main'), 'MAIN sessions (non-resumed)');
Object.entries(ty).sort((a, b) => b[1].length - a[1].length).slice(0, 4).forEach(([k, rs]) => {
  const rr = rs.filter(r => r.sys && !r.resumed); if (rr.length >= 3) compTable(rr, `subagent type '${k}'`);
});
const big = {}; withShape.forEach(r => r.toolList.forEach(([n, c]) => { (big[n] ??= { c: 0, k: 0 }); big[n].c += c; big[n].k++; }));
console.log('\nLargest individual tool definitions (avg chars, subs + main):');
table(['tool', 'avg chars', '~tok', 'in runs'], Object.entries(big).map(([n, v]) => [n, Math.round(v.c / v.k), f(tk(v.c / v.k)), v.k]).sort((a, b) => b[1] - a[1]).slice(0, top).map(r => [r[0], r[1], r[2], r[3]]));

// ---- 6. what-if savings (subagents) ----
if (subC) {
  console.log('\n## 6. What-if: remove component from every subagent spawn (window)');
  const firstW = sum(sub.map(r => r.firstU.in * W.in + r.firstU.cw * W.cw + r.firstU.cr * W.cr)) / (sum(sub.map(r => r.first)) || 1);
  const turnsTot = sum(sub.map(r => r.turns)); const spawns = sub.length;
  const calib = sum(withShape.filter(r => r.kind === 'sub').map(r => r.first)) / (sum(withShape.filter(r => r.kind === 'sub').map(r => 0)) || 1);
  void calib;
  table(['component', '~tok/spawn', 'spawns', 'first-turn tok saved', 'token-reads saved (all turns)', 'weighted saved', 'share of total weighted'],
    Object.entries(subC.agg).sort((a, b) => b[1].ch - a[1].ch).slice(0, top).map(([k, a]) => {
      const tokPer = tk(a.ch / a.n); const nSp = Math.round(spawns * a.n / subC.n);
      const firstSaved = tokPer * nSp; const reads = tokPer * Math.round(turnsTot * a.n / subC.n);
      const ws = firstSaved * firstW + (reads - firstSaved) * W.cr;
      return [k, f(tokPer), nSp, f(firstSaved), f(reads), f(ws), p1(ws / (totW || 1))];
    }));
  console.log(`(uses chars/4 estimates, extrapolates present-in rate to all ${spawns} subagent spawns / ${turnsTot} turns; first-turn weight/token for subs=${firstW.toFixed(2)}; later turns at cache_read weight)`);
}
