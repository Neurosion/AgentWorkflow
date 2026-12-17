#!/usr/bin/env node
// Per-spawn metrics for subagent transcripts: first-turn cache hit, cold-start share,
// distinct cacheable prefixes per agent type, tool names sent on each spawn.
// Usage: node tools/spawn-metrics.mjs <projectsDir> [--since 2026-10-05] [--example <agentType>]
// Cache prefix = system + tools (api-request-shape). Spawns sharing a prefix can read the cache;
// each distinct prefix pays cache_write once per cache TTL.
import { createReadStream, readdirSync, statSync, readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { createHash } from 'node:crypto';
import { createInterface } from 'node:readline';

const args = process.argv.slice(2);
const root = args[0];
if (!root) { console.error('usage: spawn-metrics.mjs <projectsDir> [--since date] [--example type]'); process.exit(1); }
const opt = (n, d) => { const i = args.indexOf(n); return i < 0 ? d : args[i + 1]; };
const since = opt('--since', '');
const example = opt('--example', '');

const files = [];
(function walk(d) {
  for (const e of readdirSync(d)) {
    const p = join(d, e);
    statSync(p).isDirectory() ? walk(p) : p.endsWith('.jsonl') && /[\\/]subagents[\\/]/.test(p) && files.push(p);
  }
})(root);

const pct = (arr, p) => { if (!arr.length) return 0; const s = [...arr].sort((a, b) => a - b); return s[Math.min(s.length - 1, Math.floor(p * s.length))]; };
const f = n => n >= 1e6 ? (n / 1e6).toFixed(2) + 'M' : n >= 1e3 ? (n / 1e3).toFixed(1) + 'k' : String(Math.round(n));

const spawns = [];
for (const fp of files) {
  const mp = fp.replace(/\.jsonl$/, '.meta.json');
  let type = '?';
  if (existsSync(mp)) try { type = JSON.parse(readFileSync(mp, 'utf8')).agentType || '?'; } catch { /* keep ? */ }
  let shape = null, first = null, ts = '';
  const rl = createInterface({ input: createReadStream(fp, { encoding: 'utf8' }), crlfDelay: Infinity });
  for await (const line of rl) {
    if (!line.includes('"type":"assistant"') && !line.includes('"api-request-shape"')) continue;
    let m; try { m = JSON.parse(line); } catch { continue; }
    if (m.type === 'api-request-shape' && !shape) shape = m.shape;
    else if (m.type === 'assistant' && m.message?.usage && m.message?.model !== '<synthetic>') {
      const u = m.message.usage;
      first = { in: u.input_tokens ?? 0, cw: u.cache_creation_input_tokens ?? 0, cr: u.cache_read_input_tokens ?? 0 };
      ts = m.timestamp ?? '';
      break;
    }
  }
  if (!first || (since && ts < since)) continue;
  const tools = (shape?.tools ?? []).map(t => t.name);
  const prefix = createHash('sha1').update(JSON.stringify([shape?.system ?? '', shape?.tools ?? []])).digest('hex').slice(0, 8);
  const ctx = first.in + first.cw + first.cr;
  spawns.push({ type, ts, ...first, ctx, hit: ctx ? first.cr / ctx : 0, cold: ctx ? first.cw / ctx > 0.5 : false, tools, prefix });
}

if (example) {
  const s = spawns.find(x => x.type === example);
  if (!s) console.log(`no spawn of type ${example}`);
  else console.log(`${s.type} ${s.ts} tools(${s.tools.length}): ${s.tools.join(', ')}`);
  process.exit(0);
}

console.log(`# spawn metrics | dir=${root} | since=${since || 'all'} | spawns=${spawns.length}`);
const groups = { all: spawns };
for (const s of spawns) (groups[s.type] ??= []).push(s);
console.log('| type | spawns | first ctx p50 | first ctx p90 | cache hit p50 | cold starts | distinct prefixes | tools p50 |');
console.log('|---|---|---|---|---|---|---|---|');
for (const [t, arr] of Object.entries(groups).sort((a, b) => b[1].length - a[1].length)) {
  const ctxs = arr.map(x => x.ctx);
  const hits = arr.map(x => x.hit);
  const cold = arr.filter(x => x.cold).length;
  const prefixes = new Set(arr.map(x => x.prefix)).size;
  console.log(`| ${t} | ${arr.length} | ${f(pct(ctxs, .5))} | ${f(pct(ctxs, .9))} | ${(100 * pct(hits, .5)).toFixed(1)}% | ${cold} (${(100 * cold / arr.length).toFixed(1)}%) | ${prefixes} | ${pct(arr.map(x => x.tools.length), .5)} |`);
}
