// Detail logic for the viewer: type families and tab rows, the overview line, part chips and part users, source line spans,
// glossary lookup, and the file names the downloads use. No DOM, no network. Classic script: file:// blocks ES modules, so it
// publishes one global.
//
// Reads the normalized workflow (`AwExport.parse(...).workflow`). Every rule derives from that data; no type, state or role name
// appears here. Per move it reads `files` (types the move files), and the claim data `reads` [{role, parts, parentParts}],
// `bindings` [{property, part}] and `fields[].required`.
(function () {
  'use strict';

  const list = (value) => (Array.isArray(value) ? value : []);
  const stateOf = (workflow, typeName, stateName) => {
    const type = workflow.types.find((t) => t.name === typeName);
    return type ? type.states.find((s) => s.name === stateName) : undefined;
  };

  // ---- families

  // type -> types that file it (a move lists it in `files`), in type order; a type never files itself.
  function parentsOf(workflow) {
    const parents = new Map(workflow.types.map((t) => [t.name, []]));
    for (const type of workflow.types) {
      const filed = new Set();
      for (const state of type.states) for (const move of state.moves) for (const child of list(move.files)) filed.add(child);
      for (const child of filed) if (child !== type.name && parents.has(child)) parents.get(child).push(type.name);
    }
    return parents;
  }

  // Types filed under `root`, directly or through children, never entering a top-level type; type order, no duplicates.
  function familyOf(workflow, root, parents) {
    const tops = new Set(workflow.topTypes);
    const seen = new Set([root]);
    const queue = [root];
    for (let head = 0; head < queue.length; head++) {
      for (const type of workflow.types) {
        if (seen.has(type.name) || tops.has(type.name) || !parents.get(type.name).includes(queue[head])) continue;
        seen.add(type.name);
        queue.push(type.name);
      }
    }
    return workflow.types.map((t) => t.name).filter((name) => name !== root && seen.has(name));
  }

  // first: top-level types, then types no other type files, in type order. A type only a loop of other types files joins
  // the first row too, so every type has a tab.
  function families(workflow) {
    const parents = parentsOf(workflow);
    const first = [];
    const add = (name) => {
      if (!first.includes(name)) first.push(name);
    };
    const declared = new Set(workflow.types.map((t) => t.name));
    workflow.topTypes.filter((name) => declared.has(name)).forEach(add);
    workflow.types.filter((t) => parents.get(t.name).length === 0).forEach((t) => add(t.name));
    const under = new Map();
    const covered = new Set(first);
    const cover = (root) => {
      const family = familyOf(workflow, root, parents);
      under.set(root, family);
      family.forEach((name) => covered.add(name));
    };
    first.slice().forEach(cover);
    for (const type of workflow.types) {
      if (covered.has(type.name)) continue;
      add(type.name);
      covered.add(type.name);
      cover(type.name);
    }
    const result = { first, under: {} };
    for (const root of first) Object.defineProperty(result.under, root, { value: under.get(root), enumerable: true, writable: true, configurable: true });
    return result;
  }

  // ---- overview line

  // Text pieces whose texts join into `Created by <roles> · also filed under <types> · Starts in <state>`; a piece with `term`
  // is a label that may carry a glossary tooltip. Parts without data are left out.
  function overview(workflow, typeName) {
    const type = workflow.types.find((t) => t.name === typeName);
    if (!type) return [];
    const creators = workflow.creators.find((c) => c.type === typeName);
    const roles = creators ? creators.roles : [];
    const parents = parentsOf(workflow).get(typeName) || [];
    const line = [];
    if (roles.length > 0) line.push({ text: 'Created by', term: 'Created by' }, { text: ' ' + roles.join(', ') });
    if (parents.length > 0) {
      if (roles.length > 0) line.push({ text: ' \u00B7 also filed under ' + parents.join(', ') });
      else line.push({ text: 'Filed under', term: 'Filed under' }, { text: ' ' + parents.join(', ') });
    }
    if (line.length > 0) line.push({ text: ' \u00B7 ' });
    line.push({ text: 'Starts in', term: 'Starts in' }, { text: ' ' + type.initial });
    return line;
  }

  // ---- part chips and part users

  const distinct = (values) => values.filter((v, i) => values.indexOf(v) === i);

  // What a state's moves read from the item, from its parent, and write; a written part is optional when every output field bound
  // to it is not required.
  function chips(workflow, typeName, stateName) {
    const state = stateOf(workflow, typeName, stateName);
    const result = { reads: [], parentReads: [], writes: [] };
    if (!state) return result;
    const reads = [];
    const parentReads = [];
    const written = new Map();
    for (const move of state.moves) {
      for (const entry of list(move.reads)) {
        reads.push(...list(entry.parts));
        parentReads.push(...list(entry.parentParts));
      }
      for (const binding of list(move.bindings)) {
        const field = list(move.fields).find((f) => f.name === binding.property);
        const optional = !(field && field.required === true);
        written.set(binding.part, written.has(binding.part) ? written.get(binding.part) && optional : optional);
      }
    }
    result.reads = distinct(reads).map((part) => ({ part, optional: false }));
    result.parentReads = distinct(parentReads).map((part) => ({ part, optional: false }));
    result.writes = [...written].map(([part, optional]) => ({ part, optional }));
    return result;
  }

  // 'type/state' of every state that reads the part (own or parent context) or has a move that binds it.
  function partUsers(workflow, part) {
    const users = new Set();
    for (const type of workflow.types) {
      for (const state of type.states) {
        const used = state.moves.some(
          (move) =>
            list(move.reads).some((entry) => list(entry.parts).includes(part) || list(entry.parentParts).includes(part)) ||
            list(move.bindings).some((binding) => binding.part === part),
        );
        if (used) users.add(type.name + '/' + state.name);
      }
    }
    return users;
  }

  // ---- source spans

  const isSkipped = (line) => {
    const text = line.trim();
    return text === '' || text.charAt(0) === '#';
  };
  const indentOf = (line) => line.length - line.replace(/^ +/, '').length;

  // Key of a block mapping line, or null: `name:`, `"name":` or `'name':` followed by a space or the line end.
  function keyOf(line) {
    const match = /^(?:"((?:[^"\\]|\\.)*)"|'([^']*)'|([^\s:#'"][^:#]*?))\s*:(?:\s|$)/.exec(line.trim());
    if (!match) return null;
    return match[1] !== undefined ? match[1] : match[2] !== undefined ? match[2] : match[3];
  }

  // Index after the last line nested under lines[start]; blanks and comments never end a block. Never past `limit`.
  function blockEnd(lines, start, limit) {
    const depth = start < 0 ? -1 : indentOf(lines[start]);
    let last = start;
    for (let i = start + 1; i < limit; i++) {
      if (isSkipped(lines[i])) continue;
      if (indentOf(lines[i]) <= depth) break;
      last = i;
    }
    return last + 1;
  }

  // Line of the key `name` among the direct children of the block that starts at `start` (-1 = the document) and ends before `limit`.
  function childKey(lines, name, start, limit) {
    const depth = start < 0 ? -1 : indentOf(lines[start]);
    let childDepth = -1;
    for (let i = start + 1; i < limit; i++) {
      if (isSkipped(lines[i])) continue;
      const here = indentOf(lines[i]);
      if (here <= depth) return -1;
      if (childDepth < 0) childDepth = here;
      if (here === childDepth && keyOf(lines[i]) === name) return i;
    }
    return -1;
  }

  function descend(lines, path) {
    let start = -1;
    let limit = lines.length;
    for (const name of path) {
      const at = childKey(lines, name, start, limit);
      if (at < 0) return null;
      limit = blockEnd(lines, at, limit);
      start = at;
    }
    return { start, limit };
  }

  // A `shared:` list entry of the type that holds the trigger as a key; the entry runs from its `- ` line to the next one.
  function sharedEntry(lines, typeName, trigger) {
    const type = descend(lines, ['types', typeName]);
    if (!type) return null;
    const shared = childKey(lines, 'shared', type.start, type.limit);
    if (shared < 0) return null;
    const end = blockEnd(lines, shared, type.limit);
    let depth = -1;
    const starts = [];
    for (let i = shared + 1; i < end; i++) {
      if (isSkipped(lines[i]) || !/^\s*- /.test(lines[i])) continue;
      if (depth < 0) depth = indentOf(lines[i]);
      if (indentOf(lines[i]) === depth) starts.push(i);
    }
    for (let n = 0; n < starts.length; n++) {
      const from = starts[n];
      const limit = n + 1 < starts.length ? starts[n + 1] : end;
      let last = from;
      let holds = false;
      for (let i = from; i < limit; i++) {
        if (isSkipped(lines[i])) continue;
        last = i;
        if (keyOf(lines[i].replace(/^(\s*)- +/, '$1')) === trigger) holds = true;
      }
      if (holds) return { from, to: last + 1 };
    }
    return null;
  }

  // Lines of a move in the definition text, 0-based, `to` exclusive: the trigger's block under types > type > states > state >
  // actions, else the `shared:` entry of the type that holds the trigger. Block YAML only; anything else gives [].
  function spans(source, typeName, stateName, trigger) {
    if (typeof source !== 'string' || source === '') return [];
    const lines = source.split('\n').map((line) => line.replace(/\r$/, ''));
    const actions = descend(lines, ['types', typeName, 'states', stateName, 'actions']);
    if (actions) {
      const at = childKey(lines, trigger, actions.start, actions.limit);
      if (at >= 0) return [{ from: at, to: blockEnd(lines, at, actions.limit) }];
    }
    const entry = sharedEntry(lines, typeName, trigger);
    return entry ? [entry] : [];
  }

  // ---- terms and file names

  // Glossary text for a label; the label must equal a term exactly.
  function termOf(workflow, label) {
    const entry = workflow.glossary.find((g) => g.term === label);
    return entry ? entry.text : undefined;
  }

  // Last path segment; the export refuses separators, so this is defence in depth.
  function baseName(file) {
    const parts = String(file).split(/[\\/]/);
    return parts[parts.length - 1];
  }

  // default.workflow.yaml -> default.workflow.png
  function imageName(sourceFile) {
    const name = baseName(sourceFile);
    if (name === '' || name === '.' || name === '..') return 'workflow.png';
    const dot = name.lastIndexOf('.');
    return (dot > 0 ? name.slice(0, dot) : name) + '.png';
  }

  // What the source download saves: the definition file name and the text exactly as the export holds it.
  function sourceDownload(sourceFile, source) {
    return { name: baseName(sourceFile), text: source };
  }

  globalThis.AwDetail = { families, overview, chips, partUsers, spans, termOf, imageName, sourceDownload };
})();
