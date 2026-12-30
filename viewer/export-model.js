// Reads a workflow export (docs/workflow-export.md, format version 2): parse, validate, state detail, choose.
// No DOM, no network. Classic script: file:// blocks ES modules, so it publishes one global.
(function () {
  'use strict';

  const FORMAT = 'agentworkflow.workflow-export';
  const VERSION = 2;
  const MAX_STATES = 1000;
  const FORMAT_PROBLEM = 'not a workflow export: format must be ' + FORMAT + '.';

  const has = (obj, key) => Object.prototype.hasOwnProperty.call(obj, key);
  const isObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
  const isName = (v) => typeof v === 'string' && v.length > 0;
  const isNames = (v) => Array.isArray(v) && v.every(isName);
  const isText = (v) => typeof v === 'string' && /\S/.test(v);
  // A file name: no directory part and not a dot segment, so a download named from it cannot leave the downloads folder.
  const isFileName = (v) => isName(v) && !/[\\/]/.test(v) && v !== '.' && v !== '..';

  const field = (base, key) => (base === '' ? key : base + '.' + key);
  const at = (base, i) => base + '[' + i + ']';

  const KINDS = {
    name: [isName, 'expected a non-empty string.'],
    text: [isText, 'expected non-blank text.'],
    flag: [(v) => typeof v === 'boolean', 'expected true or false.'],
    yes: [(v) => v === true, 'expected true.'],
    list: [Array.isArray, 'expected a list.'],
    names: [isNames, 'expected a list of names.'],
    file: [isFileName, 'expected a file name without a path.'],
    string: [(v) => typeof v === 'string', 'expected text.'],
    object: [isObject, 'expected an object.'],
    count: [(v) => Number.isInteger(v) && v >= 0, 'expected a whole number.'],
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

  // Every entry of the list obj[key] must be an object; each one that is goes to checkEntry with its path.
  function checkEntries(out, obj, key, base, required, checkEntry) {
    const list = check(out, obj, key, base, 'list', required);
    if (!list) return;
    list.forEach((entry, i) => {
      const path = at(field(base, key), i);
      if (!isObject(entry)) out.push(path + ': expected an object.');
      else checkEntry(entry, path);
    });
  }

  // The keys a derived-state condition may hold, with the kind of each.
  const CONDITION = { children: 'names', 'any-in': 'names', 'all-in': 'names', 'none-in': 'names', min: 'count', lease: 'name', activity: 'name', outcome: 'name', unresolved: 'flag' };

  function checkDerived(out, type, base) {
    checkEntries(out, type, 'derived', base, false, (rule, path) => {
      check(out, rule, 'name', path, 'name', true);
      check(out, rule, 'state', path, 'name', false);
      checkEntries(out, rule, 'when', path, true, (condition, conditionPath) => {
        for (const [key, kind] of Object.entries(CONDITION)) check(out, condition, key, conditionPath, kind, false);
      });
    });
  }

  function checkSteps(out, doc) {
    checkEntries(out, doc, 'steps', '', false, (step, path) => {
      check(out, step, 'name', path, 'name', true);
      check(out, step, 'description', path, 'text', true);
    });
  }

  function checkCalls(out, obj, key, base) {
    const calls = check(out, obj, key, base, 'list', false);
    if (!calls) return;
    calls.forEach((call, i) => {
      const path = at(field(base, key), i);
      if (!isObject(call)) out.push(path + ': expected an object.');
      else {
        check(out, call, 'name', path, 'name', true);
        check(out, call, 'inputs', path, 'object', false);
        check(out, call, 'fire', path, 'name', false);
      }
    });
  }

  function checkClaim(out, claim, base) {
    check(out, claim, 'lease', base, 'name', false);
    const reads = check(out, claim, 'reads', base, 'list', false);
    if (!reads) return;
    reads.forEach((entry, i) => {
      const path = at(field(base, 'reads'), i);
      if (!isObject(entry)) {
        out.push(path + ': expected an object.');
        return;
      }
      check(out, entry, 'role', path, 'name', true);
      check(out, entry, 'parts', path, 'names', false);
      check(out, entry, 'parentParts', path, 'names', false);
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
    if (claim) checkClaim(out, claim, field(base, 'claim'));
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
    check(out, type, 'display', base, 'text', false);
    checkDerived(out, type, base);
  }

  function checkPart(out, part, base) {
    check(out, part, 'name', base, 'name', true);
    check(out, part, 'title', base, 'name', false);
    check(out, part, 'description', base, 'name', false);
  }

  function checkGlossary(out, doc) {
    const glossary = check(out, doc, 'glossary', '', 'list', true);
    if (!glossary) return;
    glossary.forEach((entry, i) => {
      const path = at('glossary', i);
      if (!isObject(entry)) {
        out.push(path + ': expected an object.');
        return;
      }
      check(out, entry, 'term', path, 'name', true);
      check(out, entry, 'text', path, 'name', true);
    });
  }

  function checkCreators(out, doc, typeNames) {
    const creators = check(out, doc, 'creators', '', 'list', true);
    if (!creators) return;
    creators.forEach((entry, i) => {
      const path = at('creators', i);
      if (!isObject(entry)) {
        out.push(path + ': expected an object.');
        return;
      }
      const type = check(out, entry, 'type', path, 'name', true);
      if (type !== undefined && !typeNames.has(type)) out.push(field(path, 'type') + ': type ' + type + ' is not declared.');
      check(out, entry, 'roles', path, 'names', true);
    });
  }

  function checkTopTypes(out, doc, typeNames) {
    const tops = check(out, doc, 'topTypes', '', 'names', true);
    if (!tops) return;
    tops.forEach((name, i) => {
      if (!typeNames.has(name)) out.push(at('topTypes', i) + ': type ' + name + ' is not declared.');
    });
  }

  // formatVersion 0 or negative reads as an old export too: the message tells the reader to export again.
  function versionProblem(version) {
    if (typeof version !== 'number') return 'not a workflow export: formatVersion must be the number ' + VERSION + '.';
    const base = 'export format version ' + version + ' is not supported (this viewer reads ' + VERSION + ').';
    return version < VERSION ? base + ' Export the workflow again with aw export-workflow.' : base;
  }

  // -> string[] of problems in document order; [] when valid. format/formatVersion failures return alone.
  function validate(doc) {
    if (!isObject(doc) || doc.format !== FORMAT) return [FORMAT_PROBLEM];
    if (doc.formatVersion !== VERSION) return [versionProblem(doc.formatVersion)];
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
    const typeNames = new Set(Array.isArray(types) ? types.filter((t) => isObject(t) && isName(t.name)).map((t) => t.name) : []);
    check(out, doc, 'sourceFile', '', 'file', true);
    check(out, doc, 'source', '', 'string', true);
    checkGlossary(out, doc);
    checkTopTypes(out, doc, typeNames);
    checkCreators(out, doc, typeNames);
    checkSteps(out, doc);
    return out;
  }

  // Own copies of the keys the viewer reads: unknown keys never reach the view.
  const optional = (target, source, key) => {
    if (has(source, key)) target[key] = source[key];
  };
  const names = (calls) => (calls || []).map((call) => call.name);
  // Calls with their inputs as plain data copies: the graph reads them to find lines between types.
  const calls = (list) =>
    (list || []).map((call) => {
      const out = { name: call.name };
      if (has(call, 'inputs')) out.inputs = JSON.parse(JSON.stringify(call.inputs));
      return out;
    });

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
    const required = isObject(output.schema) && Array.isArray(output.schema.required) ? output.schema.required : [];
    if (properties) return Object.keys(properties).map((name) => Object.assign({ name }, describe(properties[name]), { required: required.includes(name) }));
    return (output.fields || []).map((name) => ({ name, required: false }));
  }

  function normalizeMove(raw) {
    const move = { trigger: raw.trigger };
    optional(move, raw, 'to');
    move.returns = raw.returns === true;
    optional(move, raw, 'on');
    optional(move, raw, 'fires');
    optional(move, raw, 'key');
    move.roles = raw.roles.slice();
    optional(move, raw, 'description');
    if (raw.claim && has(raw.claim, 'lease')) move.lease = raw.claim.lease;
    move.steps = { guards: names(raw.guards), before: names(raw.before), do: names(raw.do), after: names(raw.after) };
    move.fields = fieldsOf(raw.output);
    move.binds = raw.output && raw.output.binds ? raw.output.binds.map((b) => b.part) : [];
    move.bindings = raw.output && raw.output.binds ? raw.output.binds.map((b) => ({ property: b.property, part: b.part })) : [];
    move.calls = { guards: calls(raw.guards), do: calls(raw.do) };
    move.afterFires = (raw.after || []).filter((call) => has(call, 'fire')).map((call) => call.fire);
    move.reads = ((raw.claim && raw.claim.reads) || []).map((r) => ({ role: r.role, parts: (r.parts || []).slice(), parentParts: (r.parentParts || []).slice() }));
    move.files = raw.output && raw.output.files ? raw.output.files.slice() : [];
    return move;
  }

  function normalizeCondition(raw) {
    const condition = {};
    for (const key of Object.keys(CONDITION)) {
      if (has(raw, key)) condition[key] = Array.isArray(raw[key]) ? raw[key].slice() : raw[key];
    }
    return condition;
  }

  function normalizeRule(raw) {
    const rule = { name: raw.name };
    optional(rule, raw, 'state');
    rule.when = raw.when.map(normalizeCondition);
    return rule;
  }

  // Step name -> description. No prototype: a step may be named like an Object member.
  function stepDescriptions(steps) {
    const out = Object.create(null);
    for (const step of steps || []) out[step.name] = step.description;
    return out;
  }

  function normalize(doc) {
    return {
      id: doc.workflow.id,
      roles: doc.roles.slice(),
      sourceFile: doc.sourceFile,
      source: doc.source,
      glossary: doc.glossary.map((g) => ({ term: g.term, text: g.text })),
      topTypes: doc.topTypes.slice(),
      creators: doc.creators.map((c) => ({ type: c.type, roles: c.roles.slice() })),
      parts: doc.parts.map((p) => {
        const part = { name: p.name };
        optional(part, p, 'title');
        optional(part, p, 'description');
        return part;
      }),
      steps: stepDescriptions(doc.steps),
      types: doc.types.map((t) => {
        const type = { name: t.name, display: has(t, 'display') ? t.display : t.name, initial: t.initial };
        optional(type, t, 'description');
        type.derived = (t.derived || []).map(normalizeRule);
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
      out.bindings = move.bindings;
      out.calls = move.calls;
      out.reads = move.reads;
      return out;
    });
    return detail;
  }

  globalThis.AwExport = { parse, validate, stateDetail, choose };
})();
