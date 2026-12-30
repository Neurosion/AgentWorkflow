// Detail logic for the viewer: type and role naming, type families and tab rows, the overview line, part chips and part users,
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

  // ---- names: every place that names a type or a role asks here

  // The display name of a type, with its identifier where the two differ.
  function typeLabel(workflow, name) {
    const type = list(workflow.types).find((t) => t.name === name);
    const display = type && type.display;
    const result = display && display !== name ? { text: display, id: name } : { text: name };
    return result;
  }

  // For places that can only show plain text.
  function typeText(workflow, name) {
    const { text, id } = typeLabel(workflow, name);
    return id === undefined ? text : `${text} (${id})`;
  }

  // Who may make a move: `phrase` stands in for the names where one says it better. `roles` still lists every given role, in
  // order, because the map also passes role lists that belong to no single move.
  function roleWords(workflow, typeName, move) {
    const all = list(workflow.roles);
    const result = { roles: move.roles };
    const guards = list(move.calls && move.calls.guards);
    if (all.length > 0 && all.every((role) => move.roles.includes(role))) result.phrase = 'any role';
    else if (guards.some((call) => call.name === 'lease-claimed-by')) result.phrase = 'whoever holds the item';
    return result;
  }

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

  // Pieces `{text}`, `{type}`, `{role}` or `{state}` that read `Created by <roles> · also filed under <types> · Starts in <state>`; a piece
  // with `term` is a label that may carry a glossary tooltip. Parts without data are left out.
  function overview(workflow, typeName) {
    const type = workflow.types.find((t) => t.name === typeName);
    if (!type) return [];
    const creators = workflow.creators.find((c) => c.type === typeName);
    const roles = creators ? creators.roles : [];
    const parents = parentsOf(workflow).get(typeName) || [];
    const commas = (names) => names.flatMap((name, i) => (i > 0 ? [{ text: ', ' }, name] : [name]));
    const who = roleWords(workflow, typeName, { roles });
    const creatorPieces = who.phrase === undefined ? commas(roles.map((role) => ({ role }))) : [{ text: who.phrase }];
    const parentPieces = commas(parents.map((parent) => ({ type: parent })));
    const line = [];
    if (roles.length > 0) line.push({ text: 'Created by', term: 'Created by' }, { text: ' ' }, ...creatorPieces);
    if (parents.length > 0) {
      if (roles.length > 0) line.push({ text: ' \u00B7 also filed under ' }, ...parentPieces);
      else line.push({ text: 'Filed under', term: 'Filed under' }, { text: ' ' }, ...parentPieces);
    }
    if (line.length > 0) line.push({ text: ' \u00B7 ' });
    line.push({ text: 'Starts in', term: 'Starts in' }, { text: ' ' }, { state: type.initial });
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

  globalThis.AwDetail = { typeLabel, typeText, roleWords, families, overview, chips, partUsers, termOf, imageName, sourceDownload };
})();
