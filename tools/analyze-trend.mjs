#!/usr/bin/env node
// Daily trend of tool-result tokens by category across Claude Code transcripts.
// Usage: node tools/analyze-trend.mjs <transcriptDir> [--bucket day|week] [--html out.html]
// --html embeds daily data in tools/trend-chart.template.html (day/week toggle done client-side).
// tokens ~= chars/4. Categories: wf (mcp__workflow__*), obs-item (vault_read of work-item notes),
// obs-role (vault_read Agents/*), obs-other (other obsidian), Read, Bash, Grep, other.
import { createReadStream, readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';

const args = process.argv.slice(2);
const root = args[0];
const arg = n => (args.includes(n) ? args[args.indexOf(n) + 1] : undefined);
const bucket = arg('--bucket') ?? 'day';
const htmlOut = arg('--html');
const files = [];
(function walk(d) { for (const e of readdirSync(d)) { const p = join(d, e); statSync(p).isDirectory() ? walk(p) : p.endsWith('.jsonl') && files.push(p); } })(root);
const text = c => typeof c === 'string' ? c : Array.isArray(c) ? c.map(x => x.text ?? '').join('') : '';
const tok = s => Math.ceil(s.length / 4);
const key = ts => {
  const d = new Date(ts);
  if (bucket === 'week') { d.setUTCDate(d.getUTCDate() - ((d.getUTCDay() + 6) % 7)); }
  return d.toISOString().slice(0, 10);
};
const cat = (name, input) => {
  if (name.startsWith('mcp__workflow__') || name.startsWith('mcp__agentworkflow__')) return 'wf';
  if (name === 'mcp__obsidian__vault_read') {
    const p = String(input?.path ?? input?.filename ?? '');
    return p.startsWith('Agents/') ? 'obs-role' : /[A-Z]+-[A-Z]+-\d+/.test(p) ? 'obs-item' : 'obs-other';
  }
  if (name.startsWith('mcp__obsidian__')) return 'obs-other';
  return ['Read', 'Bash', 'Grep'].includes(name) ? name : 'other';
};
const days = {};
const ctx = {}; // day -> get_context agg
for (const f of files) {
  const calls = new Map();
  const rl = createInterface({ input: createReadStream(f, { encoding: 'utf8' }) });
  for await (const line of rl) {
    let m; try { m = JSON.parse(line); } catch { continue; }
    const c = m.message?.content; if (!Array.isArray(c)) continue;
    for (const b of c) {
      if (b.type === 'tool_use') calls.set(b.id, b);
      else if (b.type === 'tool_result' && m.timestamp) {
        const u = calls.get(b.tool_use_id); if (!u) continue;
        const d = key(m.timestamp), t = tok(text(b.content)), k = cat(u.name, u.input);
        const row = (days[d] ??= {}); row[k] = (row[k] ?? 0) + t; row.calls = (row.calls ?? 0) + 1;
        if (u.name.endsWith('__get_context')) { const x = (ctx[d] ??= { n: 0, t: 0 }); x.n++; x.t += t; }
      }
    }
  }
}
const cols = ['wf', 'obs-item', 'obs-role', 'obs-other', 'Read', 'Bash', 'Grep', 'other'];
const k = n => Math.round(n / 1000);
console.log(`bucket=${bucket}, values in k tokens`);
console.table(Object.keys(days).sort().map(d => {
  const r = days[d]; const o = { day: d, calls: r.calls };
  for (const c of cols) o[c] = k(r[c] ?? 0);
  o.ctxCalls = ctx[d]?.n ?? 0; o.ctxAvg = ctx[d] ? Math.round(ctx[d].t / ctx[d].n) : 0;
  return o;
}));

if (htmlOut) {
  // always daily here: the page re-buckets to weeks itself
  bucket === 'day' || (() => { throw new Error('--html needs --bucket day (default)'); })();
  const data = Object.keys(days).sort().map(d => ({ day: d, ...days[d], ctxN: ctx[d]?.n ?? 0, ctxT: ctx[d]?.t ?? 0 }));
  const tpl = readFileSync(new URL('./trend-chart.template.html', import.meta.url), 'utf8');
  writeFileSync(htmlOut, tpl.replace('/*__DATA__*/[]', JSON.stringify(data)));
  console.log('wrote', htmlOut);
}
