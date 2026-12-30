// Plain words for a normalized workflow: conditions, steps, effects, causes, derived labels and closed records.
// No DOM, no network. Classic script: file:// blocks ES modules, so it publishes one global.
//
// A sentence is a list of pieces: {text} | {type} | {state} | {role}. A workflow's own type, state or role name is never part of a
// text piece, so the page can render it through its display name and link it. Needs AwGraph (viewer-graph.js).
(function () {
  'use strict';

  const has = (object, key) => Object.prototype.hasOwnProperty.call(object, key);
  const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);
  const isName = (value) => typeof value === 'string' && value.length > 0;
  const nameList = (value) => (Array.isArray(value) ? value : [value]).filter(isName);
  const isScalar = (value) => ['string', 'number', 'boolean'].includes(typeof value);

  // ---- pieces

  const typePiece = (name) => ({ type: name });
  const statePiece = (name) => ({ state: name });

  // Strings, pieces and nested lists of them, flattened; neighbouring text joins into one piece.
  function say(...parts) {
    const result = [];
    for (const part of parts.flat(Infinity)) {
      const piece = typeof part === 'string' ? { text: part } : part;
      const last = result[result.length - 1];
      if (piece.text === '') continue;
      if (piece.text !== undefined && last && last.text !== undefined) last.text += piece.text;
      else result.push(Object.assign({}, piece));
    }
    return result;
  }

  // `a`, `a or b`, `a, b or c`.
  function listed(items, last) {
    const result = items.map((item, index) => {
      if (index === 0) return [item];
      return [index === items.length - 1 ? ' ' + last + ' ' : ', ', item];
    });
    return result;
  }

  const either = (items) => listed(items, 'or');
  const states = (names) => either(nameList(names).map(statePiece));
  const types = (names) => either(nameList(names).map(typePiece));

  function partTitle(workflow, name) {
    const part = (workflow.parts || []).find((p) => p.name === name);
    const result = (part && part.title) || name;
    return result;
  }

  // ---- conditions

  const atLeast = (min) => (Number(min) > 0 ? ' (at least ' + min + ')' : '');

  // `quantifier` items of some types are in some states; no `types` means every child.
  function childrenIn(quantifier, childTypes, childStates, min) {
    if (nameList(childStates).length === 0) return null;
    const named = nameList(childTypes);
    const items = named.length > 0 ? types(named) : 'item underneath';
    return say(quantifier, ' ', items, ' is ', states(childStates), atLeast(min));
  }

  // {type: [states]} -> `a <type> in <state> or <state> or a <type> in <state>`.
  function typesInStates(map) {
    if (!isObject(map)) return null;
    const entries = Object.keys(map).filter((type) => nameList(map[type]).length > 0);
    if (entries.length === 0) return null;
    return entries.map((type, index) => [index === 0 ? 'a ' : ' or a ', typePiece(type), ' in ', states(map[type])]);
  }

  function depsSatisfied(inputs) {
    const targets = typesInStates(inputs.satisfying);
    if (!isName(inputs.link) || !targets) return null;
    return say('Every ', inputs.link, ' link points to ', targets, inputs.ancestors === true ? ', for the parent chain too' : '');
  }

  const COMPARISONS = new Map([['==', 'is'], ['!=', 'is not'], ['<', 'is less than'], ['<=', 'is at most'], ['>', 'is more than'], ['>=', 'is at least']]);
  const SUBMITTED = /^\$output\.([A-Za-z0-9_-]+)$/;

  function compare(inputs) {
    const left = typeof inputs.left === 'string' ? SUBMITTED.exec(inputs.left) : null;
    const words = COMPARISONS.get(inputs.op);
    if (!left || !words || !isScalar(inputs.right) || String(inputs.right).startsWith('$')) return null;
    return say('The submitted ' + left[1] + ' ' + words + ' ' + inputs.right);
  }

  function outputRequires(inputs) {
    const keys = nameList(inputs.keys);
    if (keys.length === 0) return null;
    return say('The submission includes ', listed(keys, 'and'));
  }

  // A closed object schema with no properties admits only the empty submission.
  function outputValid(inputs) {
    const schema = isObject(inputs.schema) ? inputs.schema : {};
    const empty = schema.type === 'object' && schema.additionalProperties === false && Object.keys(schema.properties || {}).length === 0;
    return say(empty ? 'Nothing is submitted' : "The submission matches the move's output form");
  }

  function partHas(inputs, workflow) {
    if (!isName(inputs.part)) return null;
    const title = (inputs.info && inputs.info.title) || partTitle(workflow, inputs.part);
    if (inputs.value === undefined || inputs.value === null) return say(title + ' is filled in');
    return isScalar(inputs.value) ? say(title + ' has the entry ' + inputs.value) : null;
  }

  // `type` only restates the part's own shape, so it adds nothing to the sentence.
  const WORDED_KEYS = ['type', 'minItems', 'pattern'];
  const NOT_BLANK = '\\S';

  function partHolds(inputs, workflow) {
    const constraints = Array.isArray(inputs.constraints) ? inputs.constraints : [];
    if (constraints.length !== 1 || constraints[0].predicate !== 'holds') return null;
    const arg = constraints[0].arg || {};
    const properties = (arg.schema && arg.schema.properties) || {};
    const facets = Object.keys(properties);
    if (facets.length !== 1) return null;
    const rule = properties[facets[0]];
    if (!isObject(rule) || !Object.keys(rule).every((key) => WORDED_KEYS.includes(key))) return null;
    const part = arg.parts && arg.parts[facets[0]];
    const title = (part && part.title) || partTitle(workflow, facets[0]);
    if (rule.pattern !== undefined) return rule.pattern === NOT_BLANK && rule.minItems === undefined ? say(title + ' is filled in') : null;
    if (!(rule.minItems >= 1)) return null;
    return say(title + ' has at least ' + rule.minItems + (rule.minItems === 1 ? ' entry' : ' entries'));
  }

  const withOutcome = (inputs) => (isName(inputs.outcome) ? ' with outcome ' + inputs.outcome : '');

  function linkTargetsValid(inputs) {
    const links = nameList(inputs.links);
    if (links.length === 0 || !isName(inputs.property)) return null;
    const blocked = typesInStates(inputs.blocked);
    return say(
      'Each ', either(links), ' link in ' + inputs.property + ' names an item',
      inputs['same-parent'] === true ? ' under the same parent' : '',
      inputs.satisfiable === true ? ' that can still be satisfied' : '',
      blocked ? [', and not ', blocked] : '');
  }

  function entered(inputs, limit, words) {
    const count = inputs[limit];
    if (!isName(inputs.state) || !isScalar(count)) return null;
    const reset = nameList(inputs['reset-on']);
    return say(
      'Entered ', statePiece(inputs.state), ' ' + words + ' ' + count + (Number(count) === 1 ? ' time' : ' times'),
      reset.length > 0 ? [' since the last ', states(reset)] : '');
  }

  function reviewValid(inputs, workflow) {
    const parent = inputs.of === 'parent';
    if (!isName(inputs.covers)) return say('The submitted review is valid' + (parent ? ' for the parent' : ''));
    const key = isName(inputs.key) ? ' by ' + inputs.key : '';
    return say('The submitted review covers every entry of ' + (parent ? "the parent's " : '') + partTitle(workflow, inputs.covers) + key);
  }

  const scopeTitle = (inputs, workflow) => partTitle(workflow, isName(inputs.part) ? inputs.part : 'scope');

  function pathSet(inputs) {
    const patterns = nameList(inputs.patterns).join(', ');
    if (patterns === '') return null;
    return isName(inputs.set) ? inputs.set + ' (' + patterns + ')' : patterns;
  }

  function scopeWithin(inputs, workflow) {
    const set = pathSet(inputs);
    return set === null ? null : say('Every path in ' + scopeTitle(inputs, workflow) + ' is inside ' + set);
  }

  function scopeOutside(inputs, workflow) {
    const set = pathSet(inputs);
    if (set === null) return null;
    const title = scopeTitle(inputs, workflow);
    return say('Some path in ' + title + ' is outside ' + set + ', or ' + title + ' is empty');
  }

  function scopeAllows(inputs, workflow) {
    if (!isName(inputs.path) || inputs.path.startsWith('$')) return null;
    return say(inputs.path + ' is inside ' + scopeTitle(inputs, workflow));
  }

  function pathsWithin(inputs) {
    const set = pathSet(inputs);
    return set === null ? null : say('Every listed path is inside ' + set);
  }

  const fixed = (sentence) => () => say(sentence);

  // Condition name -> (inputs, workflow) -> pieces, or null when the inputs are not ones it can word.
  // A Map, so a name such as `toString` is unknown like any other.
  const CONDITIONS = new Map(Object.entries({
    'lease-free': fixed('No one holds the claim'),
    'lease-claimed-by': fixed('The caller holds the claim'),
    'lease-expired': fixed('The claim has expired'),
    'lease-take': fixed('The claim can be taken'),
    'assigned-to': fixed('The item is unassigned or assigned to the caller'),
    'children-all-in': (i) => childrenIn('Every', i.types, i.states, i.min),
    'children-any-in': (i) => childrenIn('Some', i.types, i.states, i.min),
    'children-none-in': (i) => childrenIn('No', i.types, i.states, i.min),
    'parent-in': (i) => (nameList(i.states).length === 0 ? null : say('The parent is ', states(i.states))),
    'deps-satisfied': depsSatisfied,
    compare,
    'field-equals': (i) => (isName(i.name) && isScalar(i.value) ? say(i.name + ' is ' + i.value) : null),
    'output-requires': outputRequires,
    'output-valid': outputValid,
    'output-violations': fixed('The submission has no form problems'),
    'review-coverage': fixed('The submitted review covers every required entry'),
    'review-problems': fixed('The submitted review has no problems'),
    'review-valid': reviewValid,
    'ids-are-children': (i) => (isName(i.name) ? say('Every id in ' + i.name + ' is an item underneath this one') : null),
    'link-targets-valid': linkTargetsValid,
    'has-link': (i) => (isName(i.kind) ? say('A ' + i.kind + ' link is set') : null),
    'links-in': (i) => (isName(i.kind) && nameList(i.states).length > 0 ? say('Every ' + i.kind + ' link points to an item in ', states(i.states)) : null),
    acyclic: fixed('Links form no loop'),
    'cascade-limit': fixed('The chain of automatic moves stays within the step limit'),
    require: fixed('A required check passes'),
    'require-empty': fixed('A checked list is empty'),
    'part-has': partHas,
    'part-holds': partHolds,
    'has-unresolved': (i) => (isName(i.kind) ? say('A ' + i.kind + ' record' + withOutcome(i) + ' is still open') : null),
    'no-unresolved': (i) => (isName(i.kind) ? say('No ' + i.kind + ' record' + withOutcome(i) + ' is left open') : null),
    'resolve-activities': fixed('Open records can be closed'),
    'resolve-cited': fixed('The cited records can be closed'),
    'log-entered': (i) => entered(i, 'max', 'fewer than'),
    'log-reached': (i) => entered(i, 'min', 'at least'),
    'log-origin': (i) => (isName(i.state) ? say('The item came here from ', statePiece(i.state)) : null),
    'scope-within': scopeWithin,
    'scope-outside': scopeOutside,
    'scope-allows': scopeAllows,
    'scope-offenders': (i, workflow) => say('Every listed path is inside ' + scopeTitle(i, workflow)),
    'paths-within': pathsWithin,
  }));

  const known = (name) => CONDITIONS.has(name);

  // One entry per guard, in order; a guard with no wording keeps its name.
  function conditions(workflow, typeName, move) {
    const result = move.calls.guards.map((call) => {
      const word = CONDITIONS.get(call.name);
      const pieces = word ? word(call.inputs || {}, workflow) : null;
      return pieces ? { pieces, known: true } : { pieces: say(call.name), known: false };
    });
    return result;
  }

  // ---- steps

  const eventOf = (inputs) => (isName(inputs.event) ? inputs.event : 'an event');

  const STEPS = new Map(Object.entries({
    transition: () => 'changes the state',
    'set-field': (i) => (isName(i.name) ? 'sets ' + i.name : 'sets a field'),
    emit: (i) => 'raises ' + eventOf(i),
    'emit-effect': () => 'changes related items',
    'apply-effect': () => 'applies the changes another move sent',
    'lease-take': () => 'takes the claim',
    'lease-release': () => 'releases the claim',
    assign: () => 'assigns the item',
    unassign: () => 'clears the assignment',
    'add-link': () => 'adds a link',
    'log-activity': () => 'adds a history record',
    'resolve-activities': () => 'closes open records',
    'resolve-cited': () => 'closes the cited records',
    'record-activities': () => 'records the submitted entries',
    'record-review': () => 'records the review',
    'file-children': () => 'files the submitted items underneath',
    'create-children': () => 'creates items underneath',
    'part-add': () => 'adds to a part',
    'part-set': () => 'writes a part',
    'write-parts': () => 'writes the submitted parts',
    return: () => 'goes back to the earlier state',
    'emit-to-parent': (i) => 'sends ' + eventOf(i) + ' to the parent',
    'emit-to': (i) => 'sends ' + eventOf(i) + ' to the named item',
  }));

  // Engine wording for a built-in, else the author's description, else the name alone.
  function step(workflow, call) {
    const builtIn = STEPS.get(call.name);
    const authored = workflow.steps && has(workflow.steps, call.name) ? workflow.steps[call.name] : undefined;
    const phrase = builtIn ? builtIn(call.inputs || {}) : authored;
    const result = { name: call.name };
    if (phrase !== undefined) result.phrase = phrase;
    return result;
  }

  // ---- effects

  const TARGETS = new Map([['children', 'items underneath'], ['siblings', 'sibling items'], ['parent', 'the parent'], ['self', 'this item']]);
  const SUBMITTED_VAR = /^output\.([A-Za-z0-9_-]+)$/;

  // The affected items: who, of which types, in which states, limited to which submitted list.
  function targetOf(inputs) {
    const who = inputs.target === 'related' ? inputs.relation + ' items' : TARGETS.get(inputs.target) || String(inputs.target);
    const named = typeof inputs.named === 'string' ? SUBMITTED.exec(inputs.named) : null;
    return say(
      who,
      nameList(inputs.types).length > 0 ? [' (', types(inputs.types), ')'] : '',
      named ? ' named in ' + named[1] : '',
      nameList(inputs.states).length > 0 ? [' in ', states(inputs.states)] : '');
  }

  function assigned(field, value) {
    if (isScalar(value)) return field + ' to ' + value;
    const path = isObject(value) && typeof value.var === 'string' ? SUBMITTED_VAR.exec(value.var) : null;
    return field + ' to ' + (path ? 'the submitted ' + path[1] : 'a computed value');
  }

  const article = (word) => (/^[aeiou]/i.test(word) ? 'an ' : 'a ');

  function effect(inputs) {
    const target = targetOf(inputs);
    const clauses = [];
    if (isName(inputs.fire)) clauses.push(['Runs "' + inputs.fire + '" on ', target]);
    if (isObject(inputs.set)) {
      const fields = Object.keys(inputs.set).map((field) => assigned(field, inputs.set[field]));
      clauses.push(['Sets ', listed(fields, 'and'), ' on ', target]);
    }
    const record = inputs.record;
    if (isObject(record) && isName(record.kind)) {
      const outcome = isName(record.outcome) ? ' (' + record.outcome + ')' : '';
      clauses.push(['Adds ' + article(record.kind) + record.kind + ' record' + outcome + ' to ', target]);
    }
    if (clauses.length === 0) clauses.push(['Changes ', target]);
    const lowered = (clause) => [clause[0].charAt(0).toLowerCase() + clause[0].slice(1)].concat(clause.slice(1));
    return say(clauses.map((clause, index) => (index === 0 ? clause : ['; ', lowered(clause)])));
  }

  const effectCalls = (move) => move.calls.do.filter((call) => call.name === 'emit-effect');
  const effects = (workflow, typeName, move) => effectCalls(move).map((call) => effect(call.inputs || {}));

  // ---- causes

  const EVENTS = new Map([
    ['lease-expired', 'Runs when the claim expires'],
    ['child-settled', 'Runs when an item underneath settles'],
    ['effect', "Runs when another move's effect reaches this item"],
  ]);

  // The event behind a move and the moves that set it off.
  function causes(workflow, typeName, move) {
    const type = workflow.types.find((t) => t.name === typeName);
    const state = type.states.find((s) => s.moves.includes(move));
    const senders = (wanted, fired) => globalThis.AwGraph.senders(workflow, typeName, state.name, wanted, fired);
    const fires = (trigger) => senders((inputs) => inputs.fire === trigger);
    if (move.on === 'effect-fire') {
      // A fire route nothing in the workflow fires cannot run.
      const firedBy = isName(move.fires) ? fires(move.fires) : [];
      if (firedBy.length === 0) return { event: 'no automatic trigger', firedBy };
      return { event: 'Runs when another move fires "' + move.fires + '" on this item', firedBy };
    }
    // An effect that fires arrives as `effect-fire`, and its set and record ride along.
    if (move.on === 'effect') {
      const changes = (inputs) => inputs.fire === undefined && (inputs.set !== undefined || inputs.record !== undefined);
      return { event: EVENTS.get(move.on), firedBy: senders(changes) };
    }
    if (EVENTS.has(move.on)) return { event: EVENTS.get(move.on), firedBy: fires(move.trigger) };
    // An after-step submits its trigger, so it reaches a move that answers a trigger call only.
    const firedBy = senders((inputs) => inputs.fire === move.trigger, move.trigger);
    return firedBy.length > 0 ? { firedBy } : { event: 'no automatic trigger', firedBy };
  }

  // ---- derived labels and closed records

  const QUANTIFIERS = [['all-in', 'Every'], ['any-in', 'Some'], ['none-in', 'No']];
  const LEASES = new Map([['held', 'The claim is held'], ['free', 'No one holds the claim']]);

  function activity(condition) {
    const record = 'The last ' + condition.activity + ' record';
    const open = condition.unresolved === true;
    if (isName(condition.outcome)) return say(record + "'s outcome is " + condition.outcome + (open ? ' and it is still open' : ''));
    return say(open ? record + ' is still open' : 'There is ' + article(condition.activity) + condition.activity + ' record');
  }

  // One condition of a derived rule; a shape with no wording keeps its keys.
  function derivedCondition(condition) {
    const quantified = QUANTIFIERS.find(([key]) => condition[key] !== undefined);
    let result = null;
    if (quantified) result = childrenIn(quantified[1], condition.children, condition[quantified[0]], condition.min);
    else if (LEASES.has(condition.lease)) result = say(LEASES.get(condition.lease));
    else if (isName(condition.activity)) result = activity(condition);
    return result || say(Object.keys(condition).join(', '));
  }

  // The derived names that can apply in a state: rules bound to no state or to this one.
  function labels(workflow, typeName, stateName) {
    const type = workflow.types.find((t) => t.name === typeName);
    const rules = (type.derived || []).filter((rule) => rule.state === undefined || rule.state === stateName);
    const result = rules.map((rule) => ({ name: rule.name, when: rule.when.map(derivedCondition) }));
    return result;
  }

  // The inputs of a closing call that name record kinds.
  const CLOSED_KINDS = new Map([['resolve-activities', ['kind']], ['resolve-cited', ['kinds', 'also']]]);

  // The record kinds a state's own moves close, each once.
  function closes(workflow, typeName, stateName) {
    const type = workflow.types.find((t) => t.name === typeName);
    const state = type.states.find((s) => s.name === stateName);
    const named = (call) => (CLOSED_KINDS.get(call.name) || []).flatMap((key) => nameList((call.inputs || {})[key]));
    const kinds = state.moves.flatMap((move) => move.calls.do).flatMap(named);
    return [...new Set(kinds)];
  }

  globalThis.AwWords = { conditions, step, effects, causes, labels, closes, known, say, listed };
})();
