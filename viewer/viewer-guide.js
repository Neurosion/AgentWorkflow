// Reading help for a normalized workflow: explanations, move reading order, card marks, type relations, state links and the symbol key.
// No DOM, no network. Classic script: file:// blocks ES modules, so it publishes one global.
//
// A sentence is a list of pieces: {text} | {type} | {state} | {role}. A workflow's own type, state or role name is never part of an
// engine-written text piece, so the page can render it through its display name. Needs AwGraph (viewer-graph.js), AwDetail
// (viewer-detail.js) and AwWords (viewer-words.js).
(function () {
  'use strict';

  const SYSTEM = 'system';
  const LINK_VERBS = [['creates', 'Creates '], ['runs', 'Runs moves on '], ['checks', 'Checks ']];
  // [relation key, line kind, the line end that is the chosen type, the other end]
  const RELATIONS = [
    ['creates', 'creates', 'type', 'toType'],
    ['runs', 'runs', 'type', 'toType'],
    ['checks', 'checks', 'type', 'toType'],
    ['createdBy', 'creates', 'toType', 'type'],
    ['runBy', 'runs', 'toType', 'type'],
    ['checkedBy', 'checks', 'toType', 'type'],
  ];

  const typeOf = (workflow, typeName) => workflow.types.find((t) => t.name === typeName);
  const stateOf = (workflow, typeName, stateName) => typeOf(workflow, typeName).states.find((s) => s.name === stateName);
  const distinct = (values) => [...new Set(values)];
  const hasCall = (calls, name) => calls.some((call) => call.name === name);

  const changesState = (move, stateName) => move.returns === true || (move.to !== undefined && move.to !== stateName);
  const isClaim = (move) => move.lease !== undefined || hasCall(move.calls.do, 'lease-take');

  // ---- pieces

  const { say, listed } = globalThis.AwWords;

  const typePieces = (names) => names.map((name) => ({ type: name }));
  const statePieces = (names) => names.map((name) => ({ state: name }));
  const rolePieces = (names) => names.map((name) => ({ role: name }));

  // ---- explanations

  // The roles of the state's claim moves, each once; the engine's own role is not a worker.
  function workedBy(workflow, typeName, stateName) {
    const claims = stateOf(workflow, typeName, stateName).moves.filter(isClaim);
    const roles = claims.flatMap((move) => move.roles).filter((role) => role !== SYSTEM);
    return distinct(roles);
  }

  function stateSentence(workflow, typeName, stateName) {
    const state = stateOf(workflow, typeName, stateName);
    if (state.terminal) return say('An end state: items here are finished.');
    const workers = workedBy(workflow, typeName, stateName);
    const targets = distinct(state.moves.filter((m) => m.to !== undefined && m.to !== stateName).map((m) => m.to));
    const returns = state.moves.some((m) => m.returns === true);
    const sentences = [];
    if (workers.length > 0) sentences.push(['Worked by ', listed(rolePieces(workers), 'and'), '.']);
    if (targets.length > 0) sentences.push(['Moves lead to ', listed(statePieces(targets), 'or'), '.']);
    if (returns) sentences.push(['A move returns the item to the state it came from.']);
    if (sentences.length === 0) sentences.push(['No role claims items here and no move leads to another state.']);
    return say(sentences.map((sentence, index) => (index === 0 ? sentence : [' ', sentence])));
  }

  function mover(workflow, typeName, move) {
    const roles = move.roles.filter((role) => role !== SYSTEM);
    if (roles.length === 0) return ['The system'];
    const { phrase } = globalThis.AwDetail.roleWords(workflow, typeName, { roles, calls: move.calls });
    if (phrase !== undefined) return [phrase.charAt(0).toUpperCase() + phrase.slice(1)];
    return listed(rolePieces(roles), 'or');
  }

  function moveSentence(workflow, typeName, stateName, index) {
    const move = stateOf(workflow, typeName, stateName).moves[index];
    const who = mover(workflow, typeName, move);
    if (move.returns === true) return say(who, ' returns the item to the state it came from.');
    if (changesState(move, stateName)) return say(who, ' moves the item to ', { state: move.to }, '.');
    return say(who, isClaim(move) ? ' claims the item.' : ' keeps the item in its state.');
  }

  // The author's description where there is one. Otherwise states and moves get a sentence from their structure, and types get nothing.
  function explanation(workflow, typeName, stateName, moveIndex) {
    let subject = typeOf(workflow, typeName);
    if (stateName !== undefined) subject = stateOf(workflow, typeName, stateName);
    if (moveIndex !== undefined) subject = subject.moves[moveIndex];
    if (subject.description !== undefined) return { pieces: say(subject.description), generated: false };
    if (stateName === undefined) return null;
    const pieces = moveIndex === undefined ? stateSentence(workflow, typeName, stateName) : moveSentence(workflow, typeName, stateName, moveIndex);
    return { pieces, generated: true };
  }

  // ---- move order

  // Index of the one move that carries the item onward along the main path (AwGraph.nextForward), or -1.
  function mainMove(workflow, typeName, stateName, kinds) {
    const onward = globalThis.AwGraph.nextForward(workflow, typeName, stateName);
    const { moves } = stateOf(workflow, typeName, stateName);
    return moves.findIndex((move, i) => kinds[i] === 'forward' && move.to === onward && !isClaim(move));
  }

  // Move indexes in reading order: claims, the main forward move, other state changes, stays. Moves every open state offers are listed
  // apart, ordered the same way.
  function order(workflow, typeName, stateName) {
    const kinds = globalThis.AwGraph.analyze(typeOf(workflow, typeName)).kinds.get(stateName);
    const { moves } = stateOf(workflow, typeName, stateName);
    const main = mainMove(workflow, typeName, stateName, kinds);
    const group = (i) => {
      if (isClaim(moves[i])) return 0;
      if (i === main) return 1;
      return changesState(moves[i], stateName) ? 2 : 3;
    };
    const indexes = moves.map((move, i) => i).sort((a, b) => group(a) - group(b) || a - b);
    const own = indexes.filter((i) => kinds[i] !== 'universal');
    const universal = indexes.filter((i) => kinds[i] === 'universal');
    return { own, universal };
  }

  // ---- closed card mark

  function closedMark(workflow, typeName, stateName, index) {
    const move = stateOf(workflow, typeName, stateName).moves[index];
    const end = move.to !== undefined && stateOf(workflow, typeName, move.to).terminal;
    const edits = changesState(move, stateName) ? [] : distinct(move.binds);
    return { end, edits };
  }

  // ---- relations between types

  // AwGraph.lines leaves out a type's lines to itself; a type that files its own kind is still a relation.
  function selfCreates(workflow) {
    const result = [];
    for (const type of workflow.types) {
      const kinds = globalThis.AwGraph.analyze(type).kinds;
      for (const state of type.states) {
        state.moves.forEach((move, index) => {
          if (!move.files.includes(type.name)) return;
          const from = kinds.get(state.name)[index] === 'universal' ? null : state.name;
          result.push({ kind: 'creates', type: type.name, state: from, trigger: move.trigger, toType: type.name });
        });
      }
    }
    return result;
  }

  // The moves behind some lines, each once.
  function movesOf(lines) {
    const found = new Map();
    for (const line of lines) {
      const move = { type: line.type, state: line.state, trigger: line.trigger };
      found.set(JSON.stringify(move), move);
    }
    return [...found.values()];
  }

  // With no type: what each type creates. With one: what it does to each type and what each type does to it.
  function relations(workflow, typeName) {
    const lines = globalThis.AwGraph.lines(workflow).concat(selfCreates(workflow));
    const names = workflow.types.map((t) => t.name);
    if (typeName === null) {
      return names.map((type) => ({ type, creates: names.filter((to) => lines.some((l) => l.kind === 'creates' && l.type === type && l.toType === to)) }));
    }
    const result = {};
    for (const [key, kind, mine, other] of RELATIONS) {
      const related = lines.filter((l) => l.kind === kind && l[mine] === typeName);
      result[key] = names
        .map((type) => ({ type, moves: movesOf(related.filter((l) => l[other] === type)) }))
        .filter((entry) => entry.moves.length > 0);
    }
    return result;
  }

  // What the state's own moves do to other types, one sentence per line kind; `hidden` kinds are left out, as on the diagram.
  function stateLinks(workflow, typeName, stateName, hidden) {
    const off = new Set(hidden);
    const here = globalThis.AwGraph.lines(workflow).filter((l) => l.type === typeName && l.state === stateName);
    const result = [];
    for (const [kind, verb] of LINK_VERBS) {
      const targets = distinct(here.filter((l) => l.kind === kind).map((l) => l.toType));
      if (off.has(kind) || targets.length === 0) continue;
      result.push({ kind, pieces: say(verb, listed(typePieces(targets), 'and')) });
    }
    return result;
  }

  // ---- symbol key

  // One role per style, so every shape AwGraph.roleStyle can give a role is listed.
  function roleSymbols() {
    const roles = Array.from({ length: 64 }, (unused, i) => String(i));
    const shapes = distinct(roles.map((role) => globalThis.AwGraph.roleStyle({ roles }, role).shape));
    return shapes.map((symbol) => ({ symbol, meaning: 'Marks a role. Each role keeps its own shape and colour.' }));
  }

  const SYMBOLS = [
    { symbol: 'creates', meaning: 'A line from a move to a type whose items that move files.' },
    { symbol: 'runs', meaning: 'A line from a move to a type whose items that move runs moves on.' },
    { symbol: 'checks', meaning: 'A line from a move to a type whose items that move checks before it is allowed.' },
    ...roleSymbols(),
    { symbol: 'end', meaning: 'An end state. Items there are finished.' },
    { symbol: 'system', meaning: 'A move the engine makes by itself.' },
    { symbol: 'selection', meaning: 'The type, state or move you picked.' },
    { symbol: 'inherited', meaning: 'Part of a move that comes from a rule defined elsewhere in the file.' },
  ];

  globalThis.AwGuide = { explanation, workedBy, order, closedMark, relations, stateLinks, SYMBOLS };
})();
