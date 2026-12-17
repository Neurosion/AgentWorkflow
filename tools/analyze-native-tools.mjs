#!/usr/bin/env node
// Context cost of native Read/Bash/Grep calls across Claude Code transcripts.
// Usage: node tools/analyze-native-tools.mjs <transcriptDir> [--since 2026-10-17] [--top 15] [--cap 2000] [--big 5000]
// tokens ~= chars/4. capExcess = tokens above --cap per result (saving if output were truncated to cap).
import { createReadStream, readdirSync, statSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';

const args = process.argv.slice(2);
const root = args[0];
if (!root) { console.error('usage: analyze-native-tools.mjs <transcriptDir> [--since d] [--top n] [--cap tok] [--big tok]'); process.exit(1); }
const opt = (n, d) => { const i = args.indexOf(n); return i < 0 ? d : args[i + 1]; };
const since = opt('--since', '');
const top = +opt('--top', 15);
const cap = +opt('--cap', 2000);
const big = +opt('--big', 5000);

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
const norm = p => (p ?? '').replace(/\\/g, '/').toLowerCase();

// bash limiting heuristics
const LIMIT = /(\|\s*(head|tail|wc|grep|rg|select-object|select-string|findstr|sort\s.*\|\s*head|measure-object)\b)|--verbosity[ =]?(q|quiet|m|minimal)|\s-v\s?(q|m)\b|--filter\b|\s-n\s?\d+|--max-count|-m\s?\d+|--stat\b|--oneline|--name-only|-tl:off|--no-restore.*-v|>\s*\/?\S*(null|\.log|\.txt)|\s-(First|Last)\s/i;
function family(cmd) {
  let c = cmd.trim().replace(/^(cd\s+("[^"]+"|'[^']+'|\S+)\s*(&&|;)\s*)+/i, '');
  c = c.replace(/^(\w+=\S*\s+)+/, '');
  const t = c.split(/\s+/);
  let a = t[0] ?? '';
  if (a === 'git') { const i = t[1] === '-C' ? 3 : 1; return t[1] === '-C' ? `git -C ${t[i] ?? ''}`.trim() : `git ${t[1] ?? ''}`.trim(); }
  if (a === 'dotnet') return `dotnet ${t[1] ?? ''}`.trim();
  if (a === 'npm' || a === 'node' || a === 'gh' || a === 'pwsh' || a === 'powershell') return `${a} ${t[1] ?? ''}`.trim();
  return a.replace(/^.*[\\/]/, '');
}
const gitSub = c => { const t = c.split(/\s+/); return t[1] === '-C' ? t[3] : t[1]; };

const mk = () => ({ calls: 0, tok: 0, max: 0, over: 0, overTok: 0, capExcess: 0, side: 0, sideTok: 0, noLim: 0, noLimTok: 0, lim: 0, limTok: 0 });
const add = (s, t, side, limited) => {
  s.calls++; s.tok += t; s.max = Math.max(s.max, t);
  if (t > big) { s.over++; s.overTok += t; }
  s.capExcess += Math.max(0, t - cap);
  if (side) { s.side++; s.sideTok += t; }
  if (limited) { s.lim++; s.limTok += t; } else { s.noLim++; s.noLimTok += t; }
};
const get = (o, k) => (o[k] ??= mk());

const agg = { Read: mk(), Bash: mk(), Grep: mk() };
const readPath = {}, readPathLim = {}, bashFam = {}, bashFamNoLim = {}, grepPat = {}, grepPath = {}, grepMode = {}, dotnet = {}, bashDup = {}, grepNoHead = mk();
const dupRead = { same: { n: 0, tok: 0 }, edited: { n: 0, tok: 0 }, unknown: { n: 0, tok: 0 } };
const dupBash = { n: 0, tok: 0 }, dupGrep = { n: 0, tok: 0 };
const dupByPath = {};
const nativeBySide = { main: { Read: 0, Bash: 0, Grep: 0 }, side: { Read: 0, Bash: 0, Grep: 0 } };
let allTok = 0, sessions = 0;

for (const f of files) {
  const calls = new Map();
  const results = [];
  const editSeq = {};   // path -> edit counter
  const seenRead = new Map(), seenBash = new Set(), seenGrep = new Set();
  let seq = 0;
  const rl = createInterface({ input: createReadStream(f, { encoding: 'utf8' }) });
  for await (const line of rl) {
    let m; try { m = JSON.parse(line); } catch { continue; }
    const c = m.message?.content;
    if (!Array.isArray(c)) continue;
    for (const b of c) {
      if (b.type === 'tool_use') {
        seq++;
        const n = b.name;
        if (n === 'Edit' || n === 'Write' || n === 'MultiEdit' || n === 'NotebookEdit') {
          const p = norm(b.input?.file_path ?? b.input?.notebook_path); if (p) editSeq[p] = (editSeq[p] ?? 0) + 1;
        } else if (n === 'Bash' && /\b(sed\s+-i|>>?\s*\S|Set-Content|Out-File|Add-Content|git\s+(checkout|restore|stash|pull|merge|reset))/.test(b.input?.command ?? '')) {
          editSeq['*bash*'] = (editSeq['*bash*'] ?? 0) + 1; // opaque possible modification
        }
        if (n === 'Read' || n === 'Bash' || n === 'Grep') {
          calls.set(b.id, { name: n, input: b.input ?? {}, side: !!m.isSidechain, edits: n === 'Read' ? editSeq[norm(b.input?.file_path)] ?? 0 : 0, bashEdits: editSeq['*bash*'] ?? 0 });
        }
      } else if (b.type === 'tool_result') {
        const t = tok(text(b.content));
        if (since && (m.timestamp ?? '') < since) continue;
        allTok += t;
        const call = calls.get(b.tool_use_id);
        if (call) results.push({ call, t });
      }
    }
  }
  if (results.length) sessions++;
  for (const { call, t } of results) {
    const { name, input, side } = call;
    nativeBySide[side ? 'side' : 'main'][name] += t;
    if (name === 'Read') {
      const p = norm(input.file_path);
      const limited = input.offset != null || input.limit != null;
      add(agg.Read, t, side, limited);
      add(get(readPath, p), t, side, limited);
      const key = `${p}|${input.offset ?? ''}|${input.limit ?? ''}|${input.pages ?? ''}`;
      if (seenRead.has(key)) {
        const prev = seenRead.get(key);
        const kind = call.edits !== prev.edits ? 'edited' : call.bashEdits !== prev.bashEdits ? 'unknown' : 'same';
        dupRead[kind].n++; dupRead[kind].tok += t;
        const d = (dupByPath[p] ??= { n: 0, tok: 0, edited: 0 }); d.n++; d.tok += t; if (kind === 'edited') d.edited++;
      }
      seenRead.set(key, { edits: call.edits, bashEdits: call.bashEdits });
    } else if (name === 'Bash') {
      const cmd = input.command ?? '';
      const limited = LIMIT.test(cmd);
      add(agg.Bash, t, side, limited);
      const fam = family(cmd);
      add(get(bashFam, fam), t, side, limited);
      if (!limited) add(get(bashFamNoLim, fam), t, side, false);
      if (/^dotnet\s+(build|test|run|restore|publish)/.test(cmd.replace(/^(cd\s+\S+\s*(&&|;)\s*)+/, ''))) {
        const sub = family(cmd);
        const v = /--verbosity[ =]?(\w+)|\s-v\s?(\w+)/.exec(cmd);
        add(get(dotnet, `${sub} ${v ? 'v=' + (v[1] ?? v[2]) : '(default verbosity)'}`), t, side, limited);
      }
      if (seenBash.has(cmd)) { dupBash.n++; dupBash.tok += t; (bashDup[fam] ??= { n: 0, tok: 0 }, bashDup[fam].n++, bashDup[fam].tok += t); }
      seenBash.add(cmd);
    } else {
      const mode = input.output_mode ?? 'files_with_matches(default)';
      const hasHead = input.head_limit != null;
      add(agg.Grep, t, side, hasHead);
      add(get(grepMode, mode), t, side, hasHead);
      if (!hasHead) add(grepNoHead, t, side, false);
      add(get(grepPat, input.pattern ?? ''), t, side, hasHead);
      add(get(grepPath, norm(input.path ?? '(cwd)')), t, side, hasHead);
      const key = JSON.stringify(input);
      if (seenGrep.has(key)) { dupGrep.n++; dupGrep.tok += t; }
      seenGrep.add(key);
    }
  }
}

const pct = (a, b) => b ? +(100 * a / b).toFixed(1) : 0;
const rows = (o, n = top, key = 'tok') => Object.entries(o).sort((a, b) => b[1][key] - a[1][key]).slice(0, n).map(([k, s]) => ({
  key: k.length > 70 ? k.slice(0, 67) + '...' : k, calls: s.calls, totTok: s.tok, avg: Math.round(s.tok / s.calls), max: s.max,
  'n>big': s.over, 'tok>big': s.overTok, capExcess: s.capExcess, noLimCalls: s.noLim, noLimTok: s.noLimTok, sidechain: pct(s.sideTok, s.tok) + '%',
}));

console.log(`# since=${since || '(all)'} files=${files.length} sessionsWithNative=${sessions} cap=${cap} big=${big}`);
console.log(`all tool results=${allTok} tok; native Read+Bash+Grep=${agg.Read.tok + agg.Bash.tok + agg.Grep.tok} (${pct(agg.Read.tok + agg.Bash.tok + agg.Grep.tok, allTok)}%)`);
console.log('\n## totals (lim = Read offset/limit, Bash limiter heuristic, Grep head_limit)');
console.table(Object.entries(agg).map(([k, s]) => ({
  tool: k, calls: s.calls, totTok: s.tok, avg: Math.round(s.tok / s.calls), max: s.max, 'share>big%': pct(s.overTok, s.tok), capExcess: s.capExcess,
  limCalls: s.lim, limAvg: Math.round(s.limTok / (s.lim || 1)), noLimCalls: s.noLim, noLimAvg: Math.round(s.noLimTok / (s.noLim || 1)), noLimTok: s.noLimTok,
})));

console.log('\n## 1. Read: top paths by tokens');
console.table(rows(readPath));
console.log(`Read calls >big: ${agg.Read.over} of ${agg.Read.calls} (${pct(agg.Read.over, agg.Read.calls)}% calls, ${pct(agg.Read.overTok, agg.Read.tok)}% tokens)`);
console.log('Read duplicates (same path+offset+limit in one transcript):');
console.table(Object.entries(dupRead).map(([k, v]) => ({ kind: { same: 'file unchanged between', edited: 'edited between (Edit/Write)', unknown: 'unknown (Bash may have modified)' }[k], n: v.n, wastedTok: v.tok })));
console.log('top dup-read paths:');
console.table(Object.entries(dupByPath).sort((a, b) => b[1].tok - a[1].tok).slice(0, top).map(([k, v]) => ({ path: k.slice(-70), dupN: v.n, wastedTok: v.tok, ofWhichEdited: v.edited })));

console.log('\n## 2. Bash: families by tokens');
console.table(rows(bashFam));
console.log('Bash families, calls WITHOUT limiter (by tokens):');
console.table(rows(bashFamNoLim));
console.log('dotnet build/test/run/restore by verbosity:');
console.table(rows(dotnet, 20));
console.log(`Bash duplicate commands (identical string, same transcript): n=${dupBash.n} tok=${dupBash.tok}`);
console.table(Object.entries(bashDup).sort((a, b) => b[1].tok - a[1].tok).slice(0, 8).map(([k, v]) => ({ family: k, dupN: v.n, wastedTok: v.tok })));

console.log('\n## 3. Grep');
console.log('by output_mode:'); console.table(rows(grepMode));
console.log(`no head_limit: ${grepNoHead.calls} calls, ${grepNoHead.tok} tok, avg ${Math.round(grepNoHead.tok / (grepNoHead.calls || 1))}, capExcess ${grepNoHead.capExcess}`);
console.log('top patterns:'); console.table(rows(grepPat));
console.log('top paths:'); console.table(rows(grepPath));
console.log(`Grep duplicate calls: n=${dupGrep.n} tok=${dupGrep.tok}`);

console.log('\n## 4. Main vs subagent (isSidechain) result tokens');
console.table(['Read', 'Bash', 'Grep'].map(k => ({
  tool: k, main: nativeBySide.main[k], subagent: nativeBySide.side[k], subagent_pct: pct(nativeBySide.side[k], nativeBySide.main[k] + nativeBySide.side[k]),
})));
