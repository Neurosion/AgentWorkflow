#!/usr/bin/env node
// Spawns the MCP server over stdio, lists tools, reports schema size per tool in three forms:
// raw, stripped (noise removed, $refs inlined), ts (TypeScript-style signature).
// Tokens ~= chars/4 (estimate; swap `tokens()` for a real counter).
// Usage: node tools/measure-tool-schemas.mjs [--exe path] [--env KEY=VAL ...] [--dump dir]
import { spawn } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const args = process.argv.slice(2);
const opt = (n, d) => { const i = args.indexOf(n); return i < 0 ? d : args[i + 1]; };
const envPairs = args.flatMap((a, i) => (args[i - 1] === '--env' ? [a] : []));
const exe = opt('--exe', 'src/AgentWorkflow.Mcp/bin/Release/net10.0/AgentWorkflow.Mcp.exe');
const dump = opt('--dump');
const env = { ...process.env };
for (const p of envPairs) { const k = p.indexOf('='); env[p.slice(0, k)] = p.slice(k + 1); }

const tokens = s => Math.ceil(s.length / 4);

// --- transforms -----------------------------------------------------------
const NOISE = new Set(['$schema', '$id', 'title', 'default', 'examples']);

function strip(node, defs, seen = []) {
  if (Array.isArray(node)) return node.map(n => strip(n, defs, seen));
  if (!node || typeof node !== 'object') return node;
  if (node.$ref) {
    const name = node.$ref.split('/').pop();
    if (seen.includes(name)) return {}; // recursive: leave open
    return strip(defs[name] ?? {}, defs, [...seen, name]);
  }
  const out = {};
  for (const [k, v] of Object.entries(node)) {
    if (NOISE.has(k) || k === '$defs' || k === 'definitions') continue;
    if (k === 'additionalProperties' && typeof v === 'boolean') continue; // keep typed maps
    out[k] = strip(v, defs, seen);
  }
  // anyOf [X, null] -> X (optionality is carried by `required`)
  if (Array.isArray(out.anyOf)) {
    const rest = out.anyOf.filter(s => s.type !== 'null');
    if (rest.length === 1) { delete out.anyOf; Object.assign(out, rest[0]); }
  }
  if (Array.isArray(out.type)) {
    const t = out.type.filter(x => x !== 'null');
    out.type = t.length === 1 ? t[0] : t;
  }
  return out;
}

function ts(n, depth = 0, desc = false) {
  const d = desc && n?.description ? ` /*${n.description}*/` : '';
  return tsCore(n, depth, desc) + d;
}
function tsCore(n, depth, desc) {
  if (!n || typeof n !== 'object' || !Object.keys(n).length) return 'any';
  if (n.const !== undefined) return JSON.stringify(n.const);
  if (n.enum) return n.enum.map(v => JSON.stringify(v)).join('|');
  for (const k of ['anyOf', 'oneOf'])
    if (n[k]) return n[k].map(s => ts(s, depth, desc)).join('|');
  const t = Array.isArray(n.type) ? n.type : [n.type];
  const one = x => {
    switch (x) {
      case 'integer': case 'number': return 'number';
      case 'array': return `${wrap(ts(n.items, depth, desc))}[]`;
      case 'object': {
        const props = n.properties ?? {};
        const req = new Set(n.required ?? []);
        const ps = Object.entries(props).map(([k, v]) => `${k}${req.has(k) ? '' : '?'}:${ts(v, depth + 1, desc)}`);
        if (!ps.length && n.additionalProperties) return `Record<string,${ts(n.additionalProperties, depth + 1, desc)}>`;
        return `{${ps.join(',')}}`;
      }
      default: return x ?? 'any';
    }
  };
  return t.map(one).join('|');
}
const wrap = s => (/[|]/.test(s) && !s.startsWith('{') ? `(${s})` : s);

// --- MCP stdio client -----------------------------------------------------
const child = spawn(exe, [], { env, stdio: ['pipe', 'pipe', 'inherit'] });
let buf = '';
const pending = new Map();
child.stdout.on('data', d => {
  buf += d;
  let i;
  while ((i = buf.indexOf('\n')) >= 0) {
    const line = buf.slice(0, i).trim(); buf = buf.slice(i + 1);
    if (!line) continue;
    const m = JSON.parse(line);
    pending.get(m.id)?.(m); pending.delete(m.id);
  }
});
let id = 0;
const send = (method, params) => new Promise(res => {
  const i = ++id; pending.set(i, res);
  child.stdin.write(JSON.stringify({ jsonrpc: '2.0', id: i, method, params }) + '\n');
});
const timer = setTimeout(() => { console.error('timeout'); child.kill(); process.exit(1); }, 30000);

await send('initialize', { protocolVersion: '2025-06-18', capabilities: {}, clientInfo: { name: 'measure', version: '0' } });
child.stdin.write(JSON.stringify({ jsonrpc: '2.0', method: 'notifications/initialized' }) + '\n');
const res = await send('tools/list', {});
clearTimeout(timer); child.kill();
if (res.error) { console.error(res.error); process.exit(1); }

// --- report ---------------------------------------------------------------
const rows = []; const tot = { desc: 0, in: 0, inS: 0, inT: 0, inD: 0, out: 0, outS: 0, outT: 0, outD: 0 };
for (const t of res.result.tools) {
  const inDefs = t.inputSchema?.$defs ?? {}, outDefs = t.outputSchema?.$defs ?? {};
  const raw = { i: JSON.stringify(t.inputSchema ?? {}), o: JSON.stringify(t.outputSchema ?? {}) };
  const si = strip(t.inputSchema ?? {}, inDefs), so = strip(t.outputSchema ?? {}, outDefs);
  const r = {
    tool: t.name, desc: tokens(t.description ?? ''),
    in: tokens(raw.i), inD: tokens(ts(si, 0, true)), inS: tokens(JSON.stringify(si)), inT: tokens(ts(si)),
    out: tokens(raw.o), outD: tokens(ts(so, 0, true)), outS: tokens(JSON.stringify(so)), outT: tokens(ts(so)),
  };
  rows.push(r); for (const k of Object.keys(tot)) tot[k] += r[k];
  if (dump) {
    mkdirSync(dump, { recursive: true });
    writeFileSync(join(dump, `${t.name}.json`), JSON.stringify(t, null, 2));
    writeFileSync(join(dump, `${t.name}.ts.txt`), `in: ${ts(si)}\nout: ${ts(so)}\n`);
  }
}
rows.sort((a, b) => b.in + b.out - (a.in + a.out));
console.table([...rows, { tool: 'TOTAL', ...tot }]);
console.log(`tools=${rows.length}  raw(in+out)=${tot.in + tot.out}  stripped=${tot.inS + tot.outS}  ts=${tot.inT + tot.outT}  ts+desc=${tot.inD + tot.outD}  desc=${tot.desc}  (tokens ~chars/4)`);
