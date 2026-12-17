// Generates deploy/grafana/dashboards/agentworkflow.json. Run: node build-dashboard.mjs
// Every window is $__range (totals) or $__interval (series); no literal period anywhere.
import { writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const DS = { type: 'prometheus', uid: 'prometheus' };
const CLAUDE_TYPES = ['input', 'output', 'cacheCreation']; // RunTokenBasis.ClaudeTypes
const CT = CLAUDE_TYPES.join('|');

// Delta form D: prior-as-zero, never increase(). Reset-safe: a negative difference (counter reset in the
// window) or an absent prior falls back per series to the in-window max.
const D = (x, w) => `(((max_over_time(${x}[${w}]) - ${x} offset ${w}) >= 0) or max_over_time(${x}[${w}]))`;
const R = '$__range', I = '$__interval';

const ws = 'aw_workspace=~"$workspace"';
const aw = (...keys) => '{' + [ws, ...keys.map(k => `${k}=~"$${k}"`)].join(',') + '}';
const awx = (extra, ...keys) => aw(...keys).replace(/}$/, ',' + extra + '}');
const claude = (extra = '') =>
  `{${ws},aw_role=~"$role",aw_item=~"$item",model=~"$model",query_source=~"$source"${extra ? ',' + extra : ''}}`;

// Newest snapshot instance per workspace (N); every gauge read goes through it.
const N = 'aw_snapshot_time_seconds == on (aw_workspace) group_left () max by (aw_workspace) (aw_snapshot_time_seconds)';
const viaN = x => `(${x} and on (service_instance_id) (${N}))`;

const TOK = 'claude_code_token_usage_tokens_total';
// Weighted tokens: each type's delta times its textbox weight. `or` unions the four type-labelled
// series, so a missing type drops out and no data at all stays empty (never a spurious 0).
const TYPES = ['input', 'output', 'cacheRead', 'cacheCreation'];
const wtok = (by, win, extra = '') =>
  `sum${by ? ` by (${by})` : ''}(${TYPES.map(t => `${D(TOK + claude(extra ? extra + `,type="${t}"` : `type="${t}"`), win)}*$w_${t}`).join(' or ')})`;
const toItem = q => `label_replace(${q}, "item", "$1", "aw_item", "(.+)")`;

let id = 0, y = 0;
const panels = [];
const row = title => { panels.push({ id: ++id, type: 'row', title, collapsed: false, gridPos: { x: 0, y, w: 24, h: 1 }, panels: [] }); y += 1; };
function panel(type, title, x, w, h, targets, { unit = 'short', decimals, desc, transformations, instant = false, options } = {}) {
  const ts = targets.map((t, i) => ({
    refId: String.fromCharCode(65 + i), datasource: DS, ...(typeof t === 'string' ? { expr: t } : t),
    ...(instant ? { instant: true, format: 'table' } : {}),
  }));
  const p = {
    id: ++id, type, title, datasource: DS, gridPos: { x, y, w, h },
    fieldConfig: { defaults: { unit, ...(decimals !== undefined ? { decimals } : {}), noValue: 'no data' }, overrides: [] },
    options: options ?? (type === 'stat' ? { reduceOptions: { calcs: ['lastNotNull'], fields: '', values: false } } : {}),
    targets: ts,
  };
  if (desc) p.description = desc;
  if (transformations) p.transformations = transformations;
  panels.push(p);
}
const endRow = h => { y += h; };
const joinOn = f => [{ id: 'joinByField', options: { byField: f, mode: 'outer' } }];
const organize = (rename, exclude = { Time: true }) => ({ id: 'organize', options: { excludeByName: exclude, renameByName: rename } });

// ---- Throughput
row('Throughput');
const HEAT = { calculate: false, rowsFrame: { layout: 'le' }, yAxis: { unit: 's' }, cellGap: 1, color: { mode: 'scheme', scheme: 'Spectral' } };
panel('heatmap', 'Cycle time distribution', 0, 12, 8,
  [{ expr: `sum by (le) (${D('aw_cycle_time_seconds_bucket' + aw('workflow'), I)})`, legendFormat: '{{le}}', format: 'heatmap' }],
  { unit: 's', options: HEAT, desc: 'Items reaching a terminal state, bucketed by total cycle time.' });
panel('piechart', 'Transitions by target state, selected range', 12, 12, 8,
  [{ expr: `sum by (to) (${D('aw_transitions_total' + aw('workflow', 'role'), R)})`, legendFormat: '{{to}}', instant: true }],
  { options: { reduceOptions: { calcs: ['lastNotNull'], fields: '', values: false }, pieType: 'pie', legend: { displayMode: 'table', placement: 'right', values: ['value', 'percent'] } } });
endRow(8);
panel('bargauge', 'Work in progress by state (newest snapshot)', 0, 24, 5,
  [{ expr: `sum by (workflow, type, state) (max by (aw_workspace, workflow, type, state) ${viaN('aw_items_wip' + aw('workflow'))})`, legendFormat: '{{workflow}} {{type}} {{state}}', instant: true }]);
endRow(5);

// ---- Tokens (weights w_* default 1: raw counts)
row('Tokens');
const WD = 'Each type delta times its w_* weight (default 1 = raw tokens).';
panel('stat', 'Tokens, selected range', 0, 8, 4, [wtok('', R)], { desc: WD });
panel('stat', 'Cache share of input tokens', 8, 8, 4,
  [`sum(${D(TOK + claude('type="cacheRead"'), R)}) / (sum(${D(TOK + claude('type=~"input|cacheRead|cacheCreation"'), R)}) > 0)`],
  { unit: 'percentunit', decimals: 1 });
panel('stat', 'Tokens per run turn', 16, 8, 4,
  [`sum(${D('aw_run_tokens_total' + aw('workflow', 'role', 'item'), R)}) / (sum(${D('aw_run_turns_total' + aw('workflow', 'role', 'item'), R)}) > 0)`]);
endRow(4);
const GB = '${groupby:csv}';
const GD = `Grouped by the groupby variable (pick one or more: model, query_source, agent_name, type, aw_role); filter with the model, source, role and item variables. query_source: main, subagent, auxiliary. ${WD}`;
panel('timeseries', 'Tokens over time, grouped by selector', 0, 12, 9, [{ expr: wtok(GB, I), legendFormat: '{{model}} {{query_source}} {{agent_name}} {{type}} {{aw_role}}' }], { desc: GD });
panel('bargauge', 'Tokens in range, grouped by selector', 12, 12, 9,
  [{ expr: `sort_desc(topk(15, ${wtok(GB, R)}))`, legendFormat: '{{model}} {{query_source}} {{agent_name}} {{type}} {{aw_role}}', instant: true }], { decimals: 0, desc: GD });
endRow(9);
panel('timeseries', 'Cache creation tokens', 0, 24, 6,
  [{ expr: `sum(${D(TOK + claude('type="cacheCreation"'), I)})`, legendFormat: 'cacheCreation' }],
  { desc: 'Cache writes cost more than reads (about 1.25-2x input). A spike means context was rebuilt. Raw tokens, not weighted.' });
endRow(6);

// One row per item and role (state is not on Claude series; role is the closest join). key = "item/role".
// item="none" is the placeholder for runs without an item (OtelRunLog.NoItem): not an item, so not a row.
const keyed = (q, item, role) =>
  `sum by (key) (label_join(label_replace(${q}, "${role}", "unattributed", "${role}", "^$"), "key", "/", "${item}", "${role}"))`;
const run = keyed(`sum by (item, role) (${D('aw_run_tokens_total' + awx('item!="none"', 'workflow', 'role', 'item'), R)})`, 'item', 'role');
const cl = keyed(`sum by (aw_item, aw_role) (${D(TOK + claude(`aw_item!="",type=~"${CT}"`), R)})`, 'aw_item', 'aw_role');
const clw = keyed(wtok('aw_item, aw_role', R, 'aw_item!=""'), 'aw_item', 'aw_role');
panel('table', 'Tokens per work item and role: workflow vs Claude', 0, 24, 10,
  [{ expr: run, legendFormat: 'workflow' }, { expr: cl, legendFormat: 'claude' },
   { expr: `(${run} or (${cl} * 0)) - (${cl} or (${run} * 0))`, legendFormat: 'difference' },
   { expr: clw, legendFormat: 'claude weighted' }],
  {
    instant: true,
    transformations: [...joinOn('key'), organize({
      key: 'item / role', 'Value #A': 'workflow tokens (aw.run.tokens)', 'Value #B': `Claude tokens (${CLAUDE_TYPES.join('+')})`,
      'Value #C': 'difference (workflow - Claude)', 'Value #D': 'Claude tokens, all types, weighted',
    }, { 'Time 1': true, 'Time 2': true, 'Time 3': true, 'Time 4': true })],
    desc: `Per item and role. Workflow side: aw_run_tokens_total. Claude side: ${CLAUDE_TYPES.join(' + ')} (no cacheRead), only series carrying aw_item; blank role shows as unattributed. Last column: all four types times the w_* weights. A missing side shows empty; the difference treats it as 0. State is not on Claude series, so role stands in.`,
  });
endRow(10);

// ---- Workflow health
row('Workflow health');
// Stage duration histogram: de-accumulate the cumulative le buckets into one row per bucket (bounds are fixed in the engine).
const BOUNDS = [['60.0', '1m'], ['300.0', '5m'], ['900.0', '15m'], ['1800.0', '30m'], ['3600.0', '1h'], ['7200.0', '2h'],
  ['14400.0', '4h'], ['28800.0', '8h'], ['86400.0', '1d'], ['259200.0', '3d'], ['604800.0', '7d'], ['+Inf', 'over 7d']];
const cum = le => `sum(${D('aw_stage_duration_seconds_bucket' + awx(`le="${le}"`, 'workflow', 'role'), R)})`;
const stageHist = BOUNDS.map(([le, name], k) => {
  const v = k === 0 ? cum(le) : `(${cum(le)} - ${cum(BOUNDS[k - 1][0])})`;
  return `label_replace(${v}, "bucket", "${String(k + 1).padStart(2, '0')} ${k === 0 ? 'up to ' : k === BOUNDS.length - 1 ? '' : 'to '}${name}", "", "")`;
}).join(' or ');
panel('barchart', 'Stage duration distribution, selected range', 0, 12, 8,
  [{ expr: stageHist, instant: true, format: 'table' }],
  {
    transformations: [{ id: 'sortBy', options: { sort: [{ field: 'bucket' }] } }, organize({ bucket: 'time in state', Value: 'transitions' })],
    options: { xField: 'bucket', legend: { showLegend: false } },
    desc: 'Transitions in the range by how long the item sat in the from-state, per bucket (not cumulative).',
  });
panel('bargauge', 'Stage duration p95 by state', 12, 12, 8,
  [{ expr: `histogram_quantile(0.95, sum by (le, state) (${D('aw_stage_duration_seconds_bucket' + aw('workflow', 'role'), R)}))`, legendFormat: '{{state}}', instant: true }],
  { unit: 's' });
endRow(8);
panel('table', 'Rework cycles by role and state', 0, 12, 8,
  [{ expr: `sum by (role, to) (${D('aw_transitions_total' + awx('rework="true"', 'workflow', 'role'), R)})` }],
  { instant: true, transformations: [organize({ to: 'state', Value: 'rework cycles' })], desc: 'Transitions flagged rework in the range, by the role that made them and the state they entered.' });
const dur = `sum by (item) (${D('aw_item_cycle_time_seconds_total' + aw('workflow', 'item'), R)})`;
panel('table', 'End-to-end duration per item', 12, 12, 8,
  [{ expr: dur }],
  { unit: 's', instant: true, transformations: [organize({ item: 'item', Value: 'end-to-end seconds' })] });
endRow(8);
panel('stat', 'Rework share of transitions', 0, 8, 4,
  [`sum(${D('aw_transitions_total' + awx('rework="true"', 'workflow', 'role'), R)}) / (sum(${D('aw_transitions_total' + aw('workflow', 'role'), R)}) > 0)`],
  { unit: 'percentunit', decimals: 1 });
panel('stat', 'Lease expiries, selected range', 8, 8, 4,
  [`sum(${D('aw_lease_expired_total' + aw('workflow'), R)})`]);
panel('stat', 'Tool error rate', 16, 8, 4,
  [`sum(${D('aw_tool_calls_total' + awx('outcome="refused",tool!="launch"', 'workflow'), R)}) / (sum(${D('aw_tool_calls_total' + awx('tool!="launch"', 'workflow'), R)}) > 0)`],
  { unit: 'percentunit', decimals: 1 });
endRow(4);
const toolErr = `sum by (tool) (${D('aw_tool_calls_total' + awx('outcome="refused",tool!="launch"', 'workflow'), R)})`;
const toolAll = `sum by (tool) (${D('aw_tool_calls_total' + awx('tool!="launch"', 'workflow'), R)})`;
panel('bargauge', 'Tool error rate by tool', 0, 12, 8,
  [{ expr: `sort_desc(topk(20, (${toolErr} or (${toolAll} * 0)) / (${toolAll} > 0)))`, legendFormat: '{{tool}}', instant: true }],
  { unit: 'percentunit', decimals: 1, desc: 'Error calls over all calls per tool in the range; only tools with calls, top 20.' });
const bytes = `sum by (tool) (${D('aw_mcp_response_bytes_sum' + aw('workflow'), R)})`;
panel('bargauge', 'Tool response bytes by tool', 12, 12, 8,
  [{ expr: `sort_desc(topk(15, ${bytes}))`, legendFormat: '{{tool}}', instant: true }],
  { unit: 'bytes', desc: 'Response size on the wire per tool in the range: large responses bloat agent context.' });
endRow(8);
panel('timeseries', 'Violations by code', 0, 24, 5,
  [{ expr: `sum by (code) (${D('aw_violations_total' + aw('workflow', 'role'), I)})`, legendFormat: '{{code}}' }]);
endRow(5);
// Newest series per item (highest last-transition value); stale old-state series are dropped.
const L = viaN('aw_item_last_transition_seconds' + aw('workflow', 'item'));
panel('table', 'Stuck items: age since last transition (active only)', 0, 24, 8,
  [{ expr: `sort_desc(time() - (max by (aw_workspace, workflow, type, item, state, active) (${L} == on (aw_workspace, workflow, item) group_left () max by (aw_workspace, workflow, item) (${L})) and on (active) label_replace(vector(1), "active", "true", "", "")))` }],
  { unit: 's', instant: true, transformations: [organize({ Value: 'age' })] });
endRow(8);

const v = (name, label, metric) => ({
  name, label: name, type: 'query', datasource: DS, multi: true, includeAll: true, allValue: '.*',
  current: { selected: true, text: ['All'], value: ['$__all'] }, refresh: 2, sort: 1,
  definition: `label_values(${metric}, ${label})`, query: { query: `label_values(${metric}, ${label})`, refId: 'v' + name },
});
const w = t => ({
  name: 'w_' + t, label: 'w_' + t, type: 'textbox', query: '1', current: { selected: false, text: '1', value: '1' },
  options: [{ selected: true, text: '1', value: '1' }], hide: 0,
});
const groupby = {
  name: 'groupby', label: 'groupby', type: 'custom', multi: true, includeAll: false, query: 'model,query_source,agent_name,type,aw_role',
  current: { selected: true, text: ['model'], value: ['model'] },
  options: ['model', 'query_source', 'agent_name', 'type', 'aw_role'].map((o, i) => ({ selected: i === 0, text: o, value: o })),
};
const dash = {
  uid: 'agentworkflow', title: 'AgentWorkflow', tags: ['agentworkflow'], timezone: 'browser', schemaVersion: 39, version: 1, refresh: '30s',
  time: { from: 'now-6h', to: 'now' },
  templating: {
    list: [
      v('workspace', 'aw_workspace', 'aw_snapshot_time_seconds'),
      v('workflow', 'workflow', 'aw_transitions_total'),
      v('role', 'role', 'aw_transitions_total'),
      v('model', 'model', TOK),
      v('source', 'query_source', TOK),
      v('item', 'item', 'aw_item_cycles_total'),
      groupby,
      ...TYPES.map(w),
    ],
  },
  panels,
};
writeFileSync(join(dirname(fileURLToPath(import.meta.url)), '../../dashboards/agentworkflow.json'), JSON.stringify(dash, null, 2) + '\n');
