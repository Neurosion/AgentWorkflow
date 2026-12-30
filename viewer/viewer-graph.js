// Workflow graph logic for the viewer: per-type analysis, lines between types, lit sets, role styles, ELK layout input and result mapping.
// No DOM, no network. Classic script: file:// blocks ES modules, so it publishes one global.
//
// Reads the normalized workflow (`AwExport.parse(...).workflow`): types[].states[].moves[] with trigger, to, returns, roles, binds, files,
// plus `calls` {guards: [{name, inputs}], do: [{name, inputs}]}. Part use (which states read or bind a part) comes from AwDetail.partUsers.
// Every rule derives from that data; no type, state or role name appears here.
(function () {
  'use strict';

  const ZOOM_MIN = 0.08;
  const ZOOM_MAX = 2;
  const ZOOM_FACTOR = 1.2;
  const UNIVERSAL_SHARE = 0.75;
  const UNIVERSAL_MIN_OPEN = 2;
  const PATH_STEP_CAP = 20000;
  const ROLE_STYLES = 10;
  const SHAPES = ['\u25CF', '\u25A0', '\u25B2', '\u25C6', '\u2605', '\u2B22', '\u271A', '\u2716', '\u2665', '\u25D0'];

  const NODE_H = 46;
  // Mirrors the `.edge .trigger` and `.wire .act` font in viewer.css (11px Consolas); a label box is sized from it.
  const LABEL_FONT_PX = 11;
  const LABEL_CHAR_W = 0.6 * LABEL_FONT_PX;
  const LABEL_H = 1.2 * LABEL_FONT_PX;
  const LABEL_MAX = 30;
  const NODE_MIN_W = 150;
  const NODE_MAX_W = 260;
  const NODE_CHAR_W = 8;
  const NODE_PAD_W = 28;
  // What a box says under its state name: mirrors the `.sheet .node .does` font in viewer.css (11px).
  const ROW_H = 14;
  const ROW_PAD_W = 16;
  const ROW_CHARS = Math.floor((NODE_MAX_W - ROW_PAD_W) / LABEL_CHAR_W);
  const SHUT_W = 230;
  const SHUT_H = 84;
  const REGION_PADDING = '[top=42,left=14,bottom=14,right=14]';
  const FOCUS_MARGIN = 24;

  const CHECK_GUARDS = new Set(['children-all-in', 'children-any-in', 'children-none-in']);

  const stateKey = (type, state) => type + '/' + state;
  const moveKey = (type, state, index) => type + '/' + state + '/' + index;
  const sameMove = (trigger, to) => trigger + '\u0000' + (to === undefined ? '' : to);
  const names = (value) => (Array.isArray(value) ? value.filter((v) => typeof v === 'string') : []);

  // ---- analysis of one type

  // Fewest moves from `initial` over moves with a target; unreachable states share the rank after the last.
  function ranksOf(type, byName) {
    const rank = new Map([[type.initial, 0]]);
    const queue = [type.initial];
    for (let head = 0; head < queue.length; head++) {
      const state = type.states[byName.get(queue[head])];
      for (const move of state ? state.moves : []) {
        if (move.to !== undefined && byName.has(move.to) && !rank.has(move.to)) {
          rank.set(move.to, rank.get(queue[head]) + 1);
          queue.push(move.to);
        }
      }
    }
    let unreachable = 0;
    for (const value of rank.values()) if (value >= unreachable) unreachable = value + 1;
    for (const state of type.states) if (!rank.has(state.name)) rank.set(state.name, unreachable);
    return rank;
  }

  // Moves with the same trigger and target on at least 75 percent of the open states, ending the item or staying put.
  function universalMoves(type, open, byName) {
    const found = new Map();
    for (const state of open) {
      for (const move of state.moves) {
        const target = move.to === undefined ? undefined : type.states[byName.get(move.to)];
        if (move.to !== undefined && !(target && target.terminal)) continue;
        const key = sameMove(move.trigger, move.to);
        let entry = found.get(key);
        if (!entry) {
          entry = { trigger: move.trigger, to: move.to, from: [] };
          found.set(key, entry);
        }
        if (!entry.from.includes(state.name)) entry.from.push(state.name);
      }
    }
    const result = [];
    if (open.length < UNIVERSAL_MIN_OPEN) return result;
    for (const entry of found.values()) {
      if (entry.from.length / open.length < UNIVERSAL_SHARE) continue;
      const universal = { trigger: entry.trigger, from: entry.from };
      if (entry.to !== undefined) universal.to = entry.to;
      result.push(universal);
    }
    return result;
  }

  // Longest simple path from `initial` over plain moves. A terminal end beats a longer open end; ties keep the first found.
  // Depth-first with an explicit stack and a step cap, so it stays bounded on large graphs.
  function longestPath(type, byName, skip) {
    const next = new Map();
    for (const state of type.states) {
      const targets = [];
      for (const move of state.moves) {
        if (move.returns || skip.has(sameMove(move.trigger, move.to))) continue;
        if (move.to === undefined || !byName.has(move.to) || move.to === state.name || targets.includes(move.to)) continue;
        targets.push(move.to);
      }
      next.set(state.name, targets);
    }
    const terminal = (name) => type.states[byName.get(name)].terminal;
    let best = [type.initial];
    const better = (path) => {
      const last = terminal(path[path.length - 1]);
      const held = terminal(best[best.length - 1]);
      return last !== held ? last : path.length > best.length;
    };
    const path = [type.initial];
    const onPath = new Set(path);
    const cursor = [0];
    let steps = 0;
    while (path.length > 0 && steps < PATH_STEP_CAP) {
      const here = path[path.length - 1];
      const targets = next.get(here);
      const at = cursor[cursor.length - 1];
      if (at >= targets.length) {
        onPath.delete(path.pop());
        cursor.pop();
        continue;
      }
      cursor[cursor.length - 1] = at + 1;
      const to = targets[at];
      if (onPath.has(to)) continue;
      path.push(to);
      onPath.add(to);
      cursor.push(0);
      steps++;
      if (better(path)) best = path.slice();
    }
    return best;
  }

  // Kind of one move, first match wins.
  function kindOf(move, state, ctx) {
    if (ctx.universal.has(sameMove(move.trigger, move.to))) return 'universal';
    if (move.returns) return 'pause';
    if (move.to === undefined || move.to === state.name) return 'stay';
    const target = ctx.states.get(move.to);
    if (target && target.terminal && move.to !== ctx.mainPath[ctx.mainPath.length - 1]) return 'ending';
    const from = ctx.position.get(state.name);
    const to = ctx.position.get(move.to);
    if (from !== undefined && to !== undefined) return to > from ? 'forward' : 'send back';
    return ctx.rank.get(move.to) > ctx.rank.get(state.name) ? 'forward' : 'send back';
  }

  // -> { mainPath, rank, universal, kinds }; kinds maps a state name to one kind per move, by move index.
  function analyze(type) {
    const byName = new Map(type.states.map((state, i) => [state.name, i]));
    const rank = ranksOf(type, byName);
    const open = type.states.filter((s) => !s.terminal && !s.moves.some((m) => m.returns));
    const universal = universalMoves(type, open, byName);
    const universalKeys = new Set(universal.map((u) => sameMove(u.trigger, u.to)));
    const mainPath = longestPath(type, byName, universalKeys);
    const ctx = {
      universal: universalKeys,
      states: new Map(type.states.map((s) => [s.name, s])),
      mainPath,
      position: new Map(mainPath.map((name, i) => [name, i])),
      rank,
    };
    const kinds = new Map();
    for (const state of type.states) kinds.set(state.name, state.moves.map((move) => kindOf(move, state, ctx)));
    return { mainPath, rank, universal, kinds };
  }

  // The first forward move to the next state on the main path, else the first forward move, else nothing.
  function nextForward(workflow, typeName, stateName) {
    const type = workflow.types.find((t) => t.name === typeName);
    const state = type && type.states.find((s) => s.name === stateName);
    if (!state) return undefined;
    const analysis = analyze(type);
    const at = analysis.mainPath.indexOf(stateName);
    const onward = at >= 0 ? analysis.mainPath[at + 1] : undefined;
    const kinds = analysis.kinds.get(stateName);
    const forward = state.moves.filter((m, i) => kinds[i] === 'forward' && m.to !== undefined);
    const preferred = onward === undefined ? undefined : forward.find((m) => m.to === onward);
    const chosen = preferred || forward[0];
    return chosen ? chosen.to : undefined;
  }

  // ---- lines between types

  const typesNamed = (workflow) => new Set(workflow.types.map((t) => t.name));

  // children[T] = types T files (a move's output files); parents[T] = the inverse.
  function family(workflow) {
    const known = typesNamed(workflow);
    const children = new Map(workflow.types.map((t) => [t.name, []]));
    const parents = new Map(workflow.types.map((t) => [t.name, []]));
    for (const type of workflow.types) {
      for (const state of type.states) {
        for (const move of state.moves) {
          for (const file of names(move.files)) {
            if (!known.has(file)) continue;
            if (!children.get(type.name).includes(file)) children.get(type.name).push(file);
            if (!parents.get(file).includes(type.name)) parents.get(file).push(type.name);
          }
        }
      }
    }
    return { children, parents };
  }

  const inputsOf = (call) => (call && call.inputs && typeof call.inputs === 'object' ? call.inputs : {});
  const callsOf = (move, key) => (move.calls && Array.isArray(move.calls[key]) ? move.calls[key] : []);

  // The state a trigger leads to in a type: the first such move with a target.
  function leadsTo(workflow, typeName, trigger) {
    const type = workflow.types.find((t) => t.name === typeName);
    if (!type || typeof trigger !== 'string') return undefined;
    for (const state of type.states) {
      const move = state.moves.find((m) => m.trigger === trigger && m.to !== undefined);
      if (move) return move.to;
    }
    return undefined;
  }

  function runTargets(inputs, typeName, related) {
    const listed = names(inputs.types);
    if (listed.length > 0) return listed;
    if (inputs.target === 'parent') return related.parents.get(typeName);
    if (inputs.target === 'children') return related.children.get(typeName);
    return [];
  }

  function checkTargets(call, typeName, related) {
    const inputs = inputsOf(call);
    if (call.name === 'parent-in') return related.parents.get(typeName);
    const listed = names(inputs.types);
    return listed.length > 0 ? listed : names([inputs.type]);
  }

  // -> [{ kind, type, state, trigger, move, toType, toState? }]; state is null for a move every open state offers.
  // creates: output files (target = the type's initial state). runs: emit-effect (target = where its `fire` trigger leads).
  // checks: guards on other types' states, or on the parent's.
  function lines(workflow) {
    const known = typesNamed(workflow);
    const related = family(workflow);
    const initial = new Map(workflow.types.map((t) => [t.name, t.initial]));
    const result = [];
    const seen = new Set();
    for (const type of workflow.types) {
      const analysis = analyze(type);
      for (const state of type.states) {
        const kinds = analysis.kinds.get(state.name);
        state.moves.forEach((move, index) => {
          const universal = kinds[index] === 'universal';
          const add = (kind, toType, toState, fire) => {
            if (!known.has(toType) || toType === type.name) return;
            const line = { kind, type: type.name, state: universal ? null : state.name, trigger: move.trigger, move: index, toType };
            if (toState !== undefined) line.toState = toState;
            if (typeof fire === 'string') line.fire = fire;
            const id = [kind, line.type, line.state, line.trigger, toType, toState, line.fire].join('\u0000');
            if (seen.has(id)) return;
            seen.add(id);
            result.push(line);
          };
          for (const file of names(move.files)) add('creates', file, initial.get(file));
          for (const call of callsOf(move, 'do')) {
            if (call.name !== 'emit-effect') continue;
            const inputs = inputsOf(call);
            for (const target of runTargets(inputs, type.name, related)) add('runs', target, leadsTo(workflow, target, inputs.fire), inputs.fire);
          }
          for (const call of callsOf(move, 'guards')) {
            if (!CHECK_GUARDS.has(call.name) && call.name !== 'parent-in') continue;
            for (const target of checkTargets(call, type.name, related)) add('checks', target, undefined);
          }
        });
      }
    }
    return result;
  }

  // The types an effect of `typeName` reaches, its own type included.
  function reached(inputs, typeName, related) {
    if (inputs.target === 'self') return [typeName];
    const targets = runTargets(inputs, typeName, related) || [];
    if (targets.length > 0 || inputs.target !== 'related') return targets;
    return [...related.children.keys()];
  }

  // The moves whose effects reach an item of `typeName` in `stateName` and satisfy `wanted(inputs)`, and, given `fired`, the moves of
  // that type with an after-step that fires it once they have left the item there: {type, state, trigger, move}, one per type, state
  // and trigger; `move` is the index of the first that matches. Unlike `lines`, this keeps effects within one type.
  function senders(workflow, typeName, stateName, wanted, fired) {
    const related = family(workflow);
    const found = new Map();
    const hits = (inputs, sender) =>
      wanted(inputs) && (!Array.isArray(inputs.states) || inputs.states.includes(stateName)) && reached(inputs, sender, related).includes(typeName);
    for (const type of workflow.types) {
      for (const state of type.states) {
        state.moves.forEach((move, index) => {
          const after = type.name === typeName && (move.to || state.name) === stateName && (move.afterFires || []).includes(fired);
          if (!after && !callsOf(move, 'do').some((call) => call.name === 'emit-effect' && hits(inputsOf(call), type.name))) return;
          const key = JSON.stringify([type.name, state.name, move.trigger]);
          if (!found.has(key)) found.set(key, { type: type.name, state: state.name, trigger: move.trigger, move: index });
        });
      }
    }
    return [...found.values()];
  }

  // ---- what is lit

  function partUsers(workflow, part) {
    const detail = globalThis.AwDetail;
    return detail && typeof detail.partUsers === 'function' ? detail.partUsers(workflow, part) : new Set();
  }

  // Indexes of the moves in a state that act: they take the item somewhere or write a part; moves every open state offers do not count.
  function actingIn(analysis, state) {
    const kinds = analysis.kinds.get(state.name);
    const result = [];
    state.moves.forEach((move, index) => {
      if (kinds[index] === 'universal') return;
      if (move.to === undefined && names(move.binds).length === 0) return;
      result.push(index);
    });
    return result;
  }

  // A role acts in a state through an acting move.
  function actingMoves(workflow, roles) {
    const states = new Set();
    const moves = new Set();
    for (const type of workflow.types) {
      const analysis = analyze(type);
      for (const state of type.states) {
        for (const index of actingIn(analysis, state)) {
          if (!names(state.moves[index].roles).some((role) => roles.includes(role))) continue;
          states.add(stateKey(type.name, state.name));
          moves.add(moveKey(type.name, state.name, index));
        }
      }
    }
    return { states, moves };
  }

  function lineEnds(line, out) {
    if (line.state !== null) out.add(stateKey(line.type, line.state));
    if (line.toState !== undefined) out.add(stateKey(line.toType, line.toState));
  }

  function litBySelection(workflow, selection, all, out) {
    const type = workflow.types.find((t) => t.name === selection.type);
    const state = type && selection.state !== undefined ? type.states.find((s) => s.name === selection.state) : undefined;
    if (selection.line !== undefined && all[selection.line]) {
      out.lines.add(selection.line);
      lineEnds(all[selection.line], out.states);
      return;
    }
    if (!state) {
      out.active = false;
      return;
    }
    const here = stateKey(type.name, state.name);
    out.states.add(here);
    const picked = selection.move === undefined ? undefined : state.moves.findIndex((m, i) => i === selection.move || m.trigger === selection.move);
    state.moves.forEach((move, index) => {
      if (picked !== undefined && index !== picked) return;
      out.moves.add(moveKey(type.name, state.name, index));
      if (move.to !== undefined) out.states.add(stateKey(type.name, move.to));
    });
    if (picked !== undefined && picked >= 0) {
      all.forEach((line, i) => {
        if (line.type === type.name && line.state === state.name && line.move === picked) out.lines.add(i);
      });
      return;
    }
    for (const other of type.states) {
      if (other.moves.some((m) => m.to === state.name)) out.states.add(stateKey(type.name, other.name));
    }
    all.forEach((line, i) => {
      const from = line.type === type.name && line.state === state.name;
      const into = line.toType === type.name && line.toState === state.name;
      if (!from && !into) return;
      out.lines.add(i);
      lineEnds(line, out.states);
    });
  }

  // selection: { type, state, move?, line?, roles: string[], part? }
  // -> { states: Set<'type/state'>, lines: Set<line index>, moves: Set<'type/state/index'>, active }; active false = nothing dimmed.
  function lit(workflow, selection) {
    const out = { states: new Set(), lines: new Set(), moves: new Set(), active: true };
    const roles = selection.roles || [];
    if (selection.part) {
      for (const key of partUsers(workflow, selection.part)) out.states.add(key);
      return out;
    }
    if (roles.length > 0) {
      const acting = actingMoves(workflow, roles);
      out.states = acting.states;
      out.moves = acting.moves;
      lines(workflow).forEach((line, i) => {
        if (line.state !== null && acting.moves.has(moveKey(line.type, line.state, line.move))) out.lines.add(i);
      });
      return out;
    }
    litBySelection(workflow, selection, lines(workflow), out);
    return out;
  }

  // ---- role look

  function roleStyle(workflow, role) {
    const at = workflow.roles.indexOf(role);
    const index = at < 0 ? 0 : at % ROLE_STYLES;
    return { index, shape: SHAPES[index] };
  }

  // ---- layout

  const nodeWidth = (name) => Math.min(NODE_MAX_W, Math.max(NODE_MIN_W, name.length * NODE_CHAR_W + NODE_PAD_W));

  const LAYOUT_OPTIONS = {
    'elk.algorithm': 'layered',
    'elk.edgeRouting': 'ORTHOGONAL',
    'elk.layered.cycleBreaking.strategy': 'MODEL_ORDER',
    'elk.layered.considerModelOrder.strategy': 'NODES_AND_EDGES',
    'elk.layered.nodePlacement.strategy': 'NETWORK_SIMPLEX',
    'elk.layered.spacing.nodeNodeBetweenLayers': '24',
    'elk.layered.spacing.edgeNodeBetweenLayers': '14',
    'elk.layered.spacing.edgeEdgeBetweenLayers': '10',
    'elk.spacing.nodeNode': '34',
    'elk.spacing.edgeNode': '15',
    'elk.spacing.edgeEdge': '11',
    'elk.spacing.edgeLabel': '4',
    'elk.spacing.labelLabel': '4',
    'elk.spacing.labelNode': '4',
  };

  const shorten = (text, most) => (text.length > most ? text.slice(0, most - 1) + '\u2026' : text);

  // A label as ELK takes it: one box sized for the shown text, placed on the edge's centre.
  function labelInput(full, id) {
    const text = shorten(full, LABEL_MAX);
    return { id, text, width: text.length * LABEL_CHAR_W, height: LABEL_H, layoutOptions: { 'elk.edgeLabels.placement': 'CENTER' }, full };
  }

  // The label as the drawing keeps it: absolute top-left, offset by the container that holds the edge.
  function labelOut(placed, full, dx, dy) {
    return { text: placed.text, full, x: placed.x + dx, y: placed.y + dy, width: placed.width, height: placed.height };
  }

  // The point both renderers anchor a label's text on: the centre of its box.
  const labelAt = (label) => ({ x: label.x + label.width / 2, y: label.y + label.height / 2 });

  function pathOf(edge, dx, dy) {
    const points = [];
    for (const section of edge.sections || []) {
      for (const p of [section.startPoint].concat(section.bendPoints || [], [section.endPoint])) points.push({ x: p.x + dx, y: p.y + dy });
    }
    const d = points.length === 0 ? '' : 'M' + points.map((p) => p.x + ' ' + p.y).join(' L');
    return { d, points };
  }

  // Breaks a sentence between words into rows that fit the widest box.
  function wrap(sentence) {
    const rows = [];
    for (const word of sentence.split(' ')) {
      const joined = rows.length > 0 ? rows[rows.length - 1] + ' ' + word : word;
      if (rows.length > 0 && joined.length <= ROW_CHARS) rows[rows.length - 1] = joined;
      else rows.push(shorten(word, ROW_CHARS));
    }
    return rows;
  }

  // The size of a state's box and where its texts sit, measured down from its top.
  function stateBox(name, sentences) {
    const rows = sentences.flatMap(wrap).map((text, i) => ({ text, dy: NODE_H + i * ROW_H }));
    const widest = Math.max(0, ...rows.map((row) => row.text.length * LABEL_CHAR_W + ROW_PAD_W));
    return { width: Math.min(NODE_MAX_W, Math.max(nodeWidth(name), widest)), height: NODE_H + rows.length * ROW_H, nameDy: NODE_H - 12, rows };
  }

  // One box per type. An open type holds its states, laid out top to bottom; closed types are a fixed box.
  function typeNode(type, index, opened, analysis, rowsOf) {
    if (!opened.has(type.name)) return { id: 'r' + index, width: SHUT_W, height: SHUT_H };
    const boxes = type.states.map((state) => stateBox(state.name, rowsOf(type.name, state.name)));
    const children = boxes.map((box, i) => ({ id: 'r' + index + 's' + i, width: box.width, height: box.height }));
    const at = new Map(type.states.map((state, i) => [state.name, i]));
    const pairs = new Map();
    type.states.forEach((state, i) => {
      const kinds = analysis.kinds.get(state.name);
      state.moves.forEach((move, m) => {
        if (kinds[m] === 'universal' || move.to === undefined || !at.has(move.to) || move.to === state.name) return;
        const key = i + '>' + at.get(move.to);
        const pair = pairs.get(key) || { from: i, to: at.get(move.to), triggers: [] };
        pairs.set(key, pair);
        pair.triggers.push(move.trigger);
      });
    });
    const edges = [...pairs.values()].map((pair, e) => ({
      id: 'r' + index + 'e' + e,
      sources: ['r' + index + 's' + pair.from],
      targets: ['r' + index + 's' + pair.to],
      labels: pair.triggers.map((trigger, t) => labelInput(trigger, 'r' + index + 'e' + e + 'l' + t)),
    }));
    return {
      id: 'r' + index,
      children,
      edges,
      layoutOptions: Object.assign({}, LAYOUT_OPTIONS, { 'elk.direction': 'DOWN', 'elk.padding': REGION_PADDING }),
      moves: [...pairs.values()],
      boxes,
    };
  }

  // Cross-type lines of one kind between the same two types share one routed edge.
  function lineGroups(all, hidden) {
    const groups = new Map();
    all.forEach((line, index) => {
      if (hidden.has(line.kind)) return;
      const key = [line.type, line.toType, line.kind].join('\u0000');
      const group = groups.get(key) || { from: line.type, to: line.toType, members: [] };
      groups.set(key, group);
      group.members.push(index);
    });
    return [...groups.values()];
  }

  // opened: Set of type names; hidden: Set of line kinds; elk: an ELK instance; rowsOf(type, state): sentences the state's box shows.
  // -> Promise<{ width, height, regions, nodes, edges, lines }>; coordinates are all absolute.
  async function layout(workflow, opened, hidden, elk, rowsOf = () => []) {
    const all = lines(workflow);
    const analyses = workflow.types.map((type) => analyze(type));
    const typeIndex = new Map(workflow.types.map((type, i) => [type.name, i]));
    const boxes = workflow.types.map((type, i) => typeNode(type, i, opened, analyses[i], rowsOf));
    const groups = lineGroups(all, hidden);
    const root = {
      id: 'root',
      layoutOptions: Object.assign({}, LAYOUT_OPTIONS, {
        'elk.direction': 'RIGHT',
        'elk.hierarchyHandling': 'SEPARATE_CHILDREN',
        'elk.padding': '[top=12,left=12,bottom=12,right=12]',
      }),
      children: boxes.map((box) => {
        const { moves, boxes: states, ...node } = box;
        return node;
      }),
      edges: groups.map((group, g) => ({
        id: 'l' + g,
        sources: ['r' + typeIndex.get(group.from)],
        targets: ['r' + typeIndex.get(group.to)],
        labels: [labelInput(group.members.map((i) => all[i].trigger).filter((t, at, list) => list.indexOf(t) === at).join(', '), 'l' + g + 'l')],
      })),
    };
    const laid = await elk.layout(root);
    const regions = [];
    const nodes = [];
    const edges = [];
    laid.children.forEach((child, i) => {
      const type = workflow.types[i];
      const open = opened.has(type.name);
      regions.push({ type: type.name, open, x: child.x, y: child.y, width: child.width, height: child.height });
      if (!open) return;
      (child.children || []).forEach((n, s) => {
        const { nameDy, rows } = boxes[i].boxes[s];
        nodes.push({ type: type.name, state: type.states[s].name, x: child.x + n.x, y: child.y + n.y, width: n.width, height: n.height, nameDy, rows });
      });
      (child.edges || []).forEach((edge, e) => {
        const pair = boxes[i].moves[e];
        const drawn = pathOf(edge, child.x, child.y);
        const labels = (edge.labels || []).map((placed, t) => labelOut(placed, pair.triggers[t], child.x, child.y));
        edges.push({ type: type.name, from: type.states[pair.from].name, to: type.states[pair.to].name, triggers: pair.triggers, path: drawn.d, points: drawn.points, labels });
      });
    });
    const drawnLines = [];
    (laid.edges || []).forEach((edge, g) => {
      const drawn = pathOf(edge, 0, 0);
      const label = labelOut(edge.labels[0], edge.labels[0].full, 0, 0);
      for (const index of groups[g].members) drawnLines.push(Object.assign({ index }, all[index], { path: drawn.d, points: drawn.points, label }));
    });
    drawnLines.sort((a, b) => a.index - b.index);
    return { width: laid.width, height: laid.height, regions, nodes, edges, lines: drawnLines };
  }

  const union = (box, other) => {
    const right = Math.max(box.x + box.width, other.x + other.width);
    const bottom = Math.max(box.y + box.height, other.y + other.height);
    const x = Math.min(box.x, other.x);
    const y = Math.min(box.y, other.y);
    return { x, y, width: right - x, height: bottom - y };
  };

  // The box holding every given state (a closed type counts as its region) and the ends of the lines touching them.
  function focusBox(drawing, states) {
    const whole = { x: 0, y: 0, width: drawing.width, height: drawing.height };
    const boxes = [];
    const placed = new Map(drawing.nodes.map((n) => [stateKey(n.type, n.state), n]));
    const regions = new Map(drawing.regions.map((r) => [r.type, r]));
    for (const key of states) {
      const node = placed.get(key);
      const region = regions.get(key.slice(0, key.indexOf('/')));
      const box = node || (region && !region.open ? region : undefined);
      if (box) boxes.push({ x: box.x, y: box.y, width: box.width, height: box.height });
    }
    if (boxes.length === 0) return whole;
    for (const line of drawing.lines) {
      const touches = (line.state !== null && states.has(stateKey(line.type, line.state))) || (line.toState !== undefined && states.has(stateKey(line.toType, line.toState)));
      if (!touches || line.points.length === 0) continue;
      for (const p of [line.points[0], line.points[line.points.length - 1]]) boxes.push({ x: p.x, y: p.y, width: 0, height: 0 });
    }
    const box = boxes.reduce(union);
    return { x: box.x - FOCUS_MARGIN, y: box.y - FOCUS_MARGIN, width: box.width + FOCUS_MARGIN * 2, height: box.height + FOCUS_MARGIN * 2 };
  }

  const zoomStep = (current, direction) => Math.min(ZOOM_MAX, Math.max(ZOOM_MIN, direction > 0 ? current * ZOOM_FACTOR : current / ZOOM_FACTOR));

  globalThis.AwGraph = { analyze, lines, senders, lit, roleStyle, nextForward, layout, focusBox, zoomStep, actingIn, labelAt, shorten, LABEL_MAX, ZOOM_MIN, ZOOM_MAX };
})();
