// Reads a workflow export (docs/workflow-export.md, format version 1): parse, validate, state detail, layout.
// No DOM, no network. Classic script: file:// blocks ES modules, so it publishes one global.
(function () {
  'use strict';

  const FORMAT = 'agentworkflow.workflow-export';
  const VERSION = 1;
  const MAX_STATES = 1000;
  const FORMAT_PROBLEM = 'not a workflow export: format must be ' + FORMAT + '.';

  const BOX_W = 160;
  const BOX_H = 40;
  const ROW_GAP = 40;
  const GUTTER = 90;
  const MARGIN = 20;

  const has = (obj, key) => Object.prototype.hasOwnProperty.call(obj, key);
  const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
  const isName = (v) => typeof v === 'string' && v.length > 0;
  const isNames = (v) => Array.isArray(v) && v.every(isName);
  const isText = (v) => typeof v === 'string' && /\S/.test(v);

  const field = (base, key) => (base === '' ? key : base + '.' + key);
  const at = (base, i) => base + '[' + i + ']';

  const KINDS = {
    name: [isName, 'expected a non-empty string.'],
    text: [isText, 'expected non-blank text.'],
    flag: [(v) => typeof v === 'boolean', 'expected true or false.'],
    yes: [(v) => v === true, 'expected true.'],
    list: [Array.isArray, 'expected a list.'],
    names: [isNames, 'expected a list of names.'],
    object: [isObject, 'expected an object.'],
  };

  // Checks obj[key] against a kind; pushes one problem when it is missing (if required) or the wrong kind. Returns the value when it fits.
  function check(out, obj, key, base, kind, required) {
    const path = field(base, key);
    if (!has(obj, key)) {
      if (required) out.push(path + ': is required.');
      return undefined;
    }
    const value = obj[key];
    if (!KINDS[kind][0](value)) {
      out.push(path + ': ' + KINDS[kind][1]);
      return undefined;
    }
    return value;
  }

  function checkCalls(out, obj, key, base) {
    const calls = check(out, obj, key, base, 'list', false);
    if (!calls) return;
    calls.forEach((call, i) => {
      const path = at(field(base, key), i);
      if (!isObject(call)) out.push(path + ': expected an object.');
      else check(out, call, 'name', path, 'name', true);
    });
  }

  function checkOutput(out, move, base) {
    const output = check(out, move, 'output', base, 'object', false);
    if (!output) return;
    const path = field(base, 'output');
    check(out, output, 'schema', path, 'object', false);
    check(out, output, 'fields', path, 'names', false);
    const binds = check(out, output, 'binds', path, 'list', false);
    if (binds) {
      binds.forEach((bind, i) => {
        const bindPath = at(field(path, 'binds'), i);
        if (!isObject(bind)) {
          out.push(bindPath + ': expected an object.');
          return;
        }
        check(out, bind, 'property', bindPath, 'name', true);
        check(out, bind, 'part', bindPath, 'name', true);
        check(out, bind, 'mode', bindPath, 'name', true);
      });
    }
    check(out, output, 'files', path, 'names', false);
  }

  function checkMove(out, move, base, typeName, stateNames) {
    check(out, move, 'trigger', base, 'name', true);
    check(out, move, 'on', base, 'name', false);
    const to = check(out, move, 'to', base, 'name', false);
    if (to !== undefined && !stateNames.has(to)) out.push(field(base, 'to') + ': state ' + to + ' is not in type ' + typeName + '.');
    check(out, move, 'returns', base, 'yes', false);
    check(out, move, 'roles', base, 'names', true);
    const claim = check(out, move, 'claim', base, 'object', false);
    if (claim) check(out, claim, 'lease', field(base, 'claim'), 'name', false);
    for (const key of ['guards', 'before', 'do', 'after']) checkCalls(out, move, key, base);
    checkOutput(out, move, base);
    check(out, move, 'description', base, 'text', false);
  }

  function checkState(out, state, base, typeName, stateNames) {
    check(out, state, 'name', base, 'name', true);
    check(out, state, 'terminal', base, 'flag', true);
    const moves = check(out, state, 'moves', base, 'list', true);
    if (moves) {
      moves.forEach((move, i) => {
        const path = at(field(base, 'moves'), i);
        if (!isObject(move)) out.push(path + ': expected an object.');
        else checkMove(out, move, path, typeName, stateNames);
      });
    }
    check(out, state, 'description', base, 'text', false);
  }

  function checkType(out, type, base) {
    const name = check(out, type, 'name', base, 'name', true);
    check(out, type, 'idPrefix', base, 'name', false);
    const states = has(type, 'states') && Array.isArray(type.states) ? type.states : undefined;
    const stateNames = new Set(states ? states.filter((s) => isObject(s) && isName(s.name)).map((s) => s.name) : []);
    const label = name === undefined ? '?' : name;
    const initial = check(out, type, 'initial', base, 'name', true);
    if (initial !== undefined && states && !stateNames.has(initial)) {
      out.push(field(base, 'initial') + ': state ' + initial + ' is not in type ' + label + '.');
    }
    const listed = check(out, type, 'states', base, 'list', true);
    if (listed) {
      listed.forEach((state, i) => {
        const path = at(field(base, 'states'), i);
        if (!isObject(state)) out.push(path + ': expected an object.');
        else checkState(out, state, path, label, stateNames);
      });
    }
    check(out, type, 'description', base, 'text', false);
  }

  function checkPart(out, part, base) {
    check(out, part, 'name', base, 'name', true);
    check(out, part, 'title', base, 'name', false);
    check(out, part, 'description', base, 'name', false);
  }

  // -> string[] of problems in document order; [] when valid. format/formatVersion failures return alone.
  function validate(doc) {
    if (!isObject(doc) || doc.format !== FORMAT) return [FORMAT_PROBLEM];
    if (doc.formatVersion !== VERSION) {
      return typeof doc.formatVersion === 'number'
        ? ['export format version ' + doc.formatVersion + ' is not supported (this viewer reads ' + VERSION + ').']
        : ['not a workflow export: formatVersion must be the number ' + VERSION + '.'];
    }
    const out = [];
    const workflow = check(out, doc, 'workflow', '', 'object', true);
    if (workflow) check(out, workflow, 'id', 'workflow', 'name', true);
    check(out, doc, 'roles', '', 'names', true);
    const parts = check(out, doc, 'parts', '', 'list', true);
    if (parts) {
      parts.forEach((part, i) => {
        if (!isObject(part)) out.push(at('parts', i) + ': expected an object.');
        else checkPart(out, part, at('parts', i));
      });
    }
    const types = check(out, doc, 'types', '', 'list', true);
    if (types) {
      if (types.length === 0) out.push('types: no item types to show.');
      types.forEach((type, i) => {
        if (!isObject(type)) out.push(at('types', i) + ': expected an object.');
        else checkType(out, type, at('types', i));
      });
    }
    return out;
  }

  // Own copies of the keys the viewer reads: unknown keys never reach the view.
  const optional = (target, source, key) => {
    if (has(source, key)) target[key] = source[key];
  };
  const names = (calls) => (calls || []).map((call) => call.name);

  // Output schema property title/description; the contract nests them in allOf members when a part schema is refined.
  function describe(property) {
    const out = {};
    if (!isObject(property)) return out;
    const sources = [property].concat(Array.isArray(property.allOf) ? property.allOf.filter(isObject) : []);
    for (const key of ['title', 'description']) {
      const source = sources.find((s) => isText(s[key]));
      if (source) out[key] = source[key];
    }
    return out;
  }

  function fieldsOf(output) {
    if (!output) return [];
    const properties = isObject(output.schema) && isObject(output.schema.properties) ? output.schema.properties : undefined;
    if (properties) return Object.keys(properties).map((name) => Object.assign({ name }, describe(properties[name])));
    return (output.fields || []).map((name) => ({ name }));
  }

  function normalizeMove(raw) {
    const move = { trigger: raw.trigger };
    optional(move, raw, 'to');
    move.returns = raw.returns === true;
    optional(move, raw, 'on');
    move.roles = raw.roles.slice();
    optional(move, raw, 'description');
    if (raw.claim && has(raw.claim, 'lease')) move.lease = raw.claim.lease;
    move.steps = { guards: names(raw.guards), before: names(raw.before), do: names(raw.do), after: names(raw.after) };
    move.fields = fieldsOf(raw.output);
    move.binds = raw.output && raw.output.binds ? raw.output.binds.map((b) => b.part) : [];
    move.files = raw.output && raw.output.files ? raw.output.files.slice() : [];
    return move;
  }

  function normalize(doc) {
    return {
      id: doc.workflow.id,
      roles: doc.roles.slice(),
      parts: doc.parts.map((p) => {
        const part = { name: p.name };
        optional(part, p, 'title');
        optional(part, p, 'description');
        return part;
      }),
      types: doc.types.map((t) => {
        const type = { name: t.name, initial: t.initial };
        optional(type, t, 'description');
        type.states = t.states.map((s) => {
          const state = { name: s.name, terminal: s.terminal };
          optional(state, s, 'description');
          state.moves = s.moves.map(normalizeMove);
          return state;
        });
        return type;
      }),
    };
  }

  const failure = (source, problem) => ({ ok: false, error: { source, problem } });

  function withCount(problems) {
    const rest = problems.length - 1;
    if (rest === 0) return problems[0];
    return problems[0] + ' (' + rest + ' more problem' + (rest === 1 ? '' : 's') + ')';
  }

  // text: file or response body; source: file name or address, used in messages.
  function parse(text, source) {
    let doc;
    try {
      doc = JSON.parse(text);
    } catch (e) {
      const message = String((e && e.message) || '').replace(/\.+$/, '') || 'unexpected end of input';
      return failure(source, 'not JSON: ' + message + '.');
    }
    const problems = validate(doc);
    if (problems.length > 0) return failure(source, withCount(problems));
    const states = doc.types.reduce((sum, type) => sum + type.states.length, 0);
    if (states > MAX_STATES) return failure(source, 'too many states: ' + states + ' (this viewer shows at most ' + MAX_STATES + ').');
    return { ok: true, workflow: normalize(doc) };
  }

  // Picks the type and state a share link names; an unknown name falls back and is noted, never an error.
  // -> { type, state, notice }; notice is '' when nothing needs saying.
  function choose(workflow, wantType, wantState) {
    const notes = [];
    let type = wantType ? workflow.types.find((t) => t.name === wantType) : undefined;
    const known = type !== undefined;
    if (wantType && !known) notes.push('type ' + wantType + ' not in this workflow');
    if (!known) type = workflow.types[0];
    let state = type.initial;
    if (wantState) {
      if (wantType && !known) notes.push('state ' + wantState + ' not applied');
      else if (type.states.some((s) => s.name === wantState)) state = wantState;
      else notes.push('state ' + wantState + ' not in type ' + type.name);
    }
    return { type: type.name, state, notice: notes.join('. ') };
  }

  const find = (list, name) => list.find((item) => item.name === name);

  function stateDetail(workflow, typeName, stateName) {
    const type = find(workflow.types, typeName);
    const state = type && find(type.states, stateName);
    if (!state) return null;
    const detail = { name: state.name, terminal: state.terminal, initial: type.initial === state.name };
    optional(detail, state, 'description');
    detail.moves = state.moves.map((move) => {
      const out = { trigger: move.trigger };
      optional(out, move, 'to');
      out.returns = move.returns;
      optional(out, move, 'on');
      out.roles = move.roles.slice();
      optional(out, move, 'description');
      optional(out, move, 'lease');
      out.steps = move.steps;
      out.fields = move.fields;
      out.writes = move.binds
        .filter((part, i) => move.binds.indexOf(part) === i)
        .map((part) => {
          const entry = { part };
          const declared = find(workflow.parts, part);
          if (declared) {
            optional(entry, declared, 'title');
            optional(entry, declared, 'description');
          }
          return entry;
        });
      out.files = move.files;
      return out;
    });
    return detail;
  }

  // Rank = fewest moves from the initial state over moves with a target; unreachable states share the rank after the last.
  function ranks(type) {
    const rank = new Map([[type.initial, 0]]);
    const queue = [type.initial];
    for (let head = 0; head < queue.length; head++) {
      const state = find(type.states, queue[head]);
      for (const move of state ? state.moves : []) {
        if (move.to !== undefined && find(type.states, move.to) && !rank.has(move.to)) {
          rank.set(move.to, rank.get(queue[head]) + 1);
          queue.push(move.to);
        }
      }
    }
    const unreachable = Math.max(...rank.values()) + 1;
    for (const state of type.states) if (!rank.has(state.name)) rank.set(state.name, unreachable);
    return rank;
  }

  // One column of boxes top to bottom by rank, ties by declared order; deterministic.
  function layout(type) {
    const rank = ranks(type);
    const order = type.states.map((s, i) => ({ s, i })).sort((a, b) => rank.get(a.s.name) - rank.get(b.s.name) || a.i - b.i);
    const row = new Map(order.map((entry, i) => [entry.s.name, i]));
    const nodes = type.states.map((state) => ({
      name: state.name,
      rank: rank.get(state.name),
      x: GUTTER,
      y: MARGIN + row.get(state.name) * (BOX_H + ROW_GAP),
      w: BOX_W,
      h: BOX_H,
      initial: state.name === type.initial,
      terminal: state.terminal,
    }));
    const edges = [];
    const byPair = new Map();
    for (const state of type.states) {
      for (const move of state.moves) {
        if (move.to === undefined || !rank.has(move.to)) continue;
        const key = state.name + '\u0000' + move.to;
        let edge = byPair.get(key);
        if (!edge) {
          edge = { from: state.name, to: move.to, triggers: [], side: rank.get(move.to) > rank.get(state.name) ? 'forward' : 'back' };
          byPair.set(key, edge);
          edges.push(edge);
        }
        edge.triggers.push(move.trigger);
      }
    }
    const width = GUTTER * 2 + BOX_W;
    const height = MARGIN * 2 + nodes.length * BOX_H + Math.max(nodes.length - 1, 0) * ROW_GAP;
    return { width, height, nodes, edges };
  }

  globalThis.AwExport = { parse, validate, stateDetail, layout, choose };
})();
