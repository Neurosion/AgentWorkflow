// Definition text logic for the viewer: what it reads out of the YAML source. No DOM, no network. Classic script: file:// blocks
// ES modules, so it publishes one global.
(function () {
  'use strict';

  // ---- source spans

  const isSkipped = (line) => {
    const text = line.trim();
    return text === '' || text.charAt(0) === '#';
  };
  const indentOf = (line) => line.length - line.replace(/^ +/, '').length;
  const isDash = (line) => /^\s*-(\s|$)/.test(line);
  const linesOf = (source) => source.split('\n').map((line) => line.replace(/\r$/, ''));

  // Key of a block mapping line, or null: `name:`, `"name":` or `'name':` followed by a space or the line end.
  function keyOf(line) {
    const match = /^(?:"((?:[^"\\]|\\.)*)"|'([^']*)'|([^\s:#'"][^:#]*?))\s*:(?:\s|$)/.exec(line.trim());
    if (!match) return null;
    return match[1] !== undefined ? match[1] : match[2] !== undefined ? match[2] : match[3];
  }

  // Index after the last line nested under lines[start]; blanks and comments never end a block. Never past `limit`.
  function blockEnd(lines, start, limit) {
    const depth = start < 0 ? -1 : indentOf(lines[start]);
    // YAML lets the list of a key sit at the key's own column; a `- ` there is nested, not a sibling
    const listKey = start >= 0 && !isDash(lines[start]);
    let last = start;
    for (let i = start + 1; i < limit; i++) {
      if (isSkipped(lines[i])) continue;
      const here = indentOf(lines[i]);
      if (here < depth || (here === depth && !(listKey && isDash(lines[i])))) break;
      last = i;
    }
    return last + 1;
  }

  // Lines of a move in the definition text, 0-based, `to` exclusive: the state's own action block, else the whole `shared:` entry
  // whose `in` selects the state. [] when the text holds no such move.
  function spans(source, typeName, stateName, trigger) {
    const move = moveOf(source, typeName, stateName, trigger);
    if (!move) return [];
    const { from, to } = move.own || move.entry;
    return [{ from, to }];
  }

  // ---- opening explanation

  // Paragraphs of the `#` comment block the text opens with; a blank comment line splits them.
  function opening(source) {
    const paragraphs = [];
    let words = [];
    const close = () => {
      if (words.length) paragraphs.push(words.join(' '));
      words = [];
    };
    for (const line of linesOf(String(source || '').replace(/^\uFEFF/, ''))) {
      if (line.charAt(0) !== '#') break;
      const text = line.replace(/^#+/, '').trim();
      if (text) words.push(text);
      else close();
    }
    close();
    return paragraphs;
  }

  // ---- tokens

  const NUMBER = /^[-+]?\d+(\.\d+)?$/;

  // Index after the quote that closes the one at `start`; the line end when it is never closed.
  function quoteEnd(line, start) {
    const quoted = line.charAt(start) === '"' ? /"(?:[^"\\]|\\.)*"/y : /'(?:[^']|'')*'/y;
    quoted.lastIndex = start;
    return quoted.test(line) ? quoted.lastIndex : line.length;
  }

  // One line of definition text as [{text, kind}]; the texts join back to the line. `names` is {states, roles}.
  function tokens(line, names) {
    const result = [];
    let depth = 0;
    const add = (text, kind) => {
      const last = result[result.length - 1];
      if (kind === 'plain' && last && last.kind === 'plain') last.text += text;
      else result.push({ text, kind });
    };
    const startsComment = (i) => line.charAt(i) === '#' && (i === 0 || /\s/.test(line.charAt(i - 1)));
    const isColon = (i) => {
      const next = line.charAt(i + 1);
      return line.charAt(i) === ':' && (next === '' || /\s/.test(next) || (depth > 0 && ',}]'.includes(next)));
    };
    const isKey = (end) => isColon(end + /^\s*/.exec(line.slice(end))[0].length);
    const scalarEnd = (start) => {
      let end = start + 1;
      while (end < line.length && !startsComment(end) && !isColon(end) && !(depth > 0 && '[]{},'.includes(line.charAt(end)))) end++;
      return start + line.slice(start, end).trimEnd().length;
    };
    const kindOf = (text, end) => {
      if (names.states.includes(text)) return 'state';
      if (names.roles.includes(text)) return 'role';
      if (isKey(end)) return 'key';
      return NUMBER.test(text) ? 'number' : 'plain';
    };

    let i = 0;
    while (i < line.length) {
      const here = line.charAt(i);
      let end = i + 1;
      if (startsComment(i)) {
        end = line.length;
        add(line.slice(i), 'comment');
      } else if (here === '"' || here === "'") {
        end = quoteEnd(line, i);
        add(line.slice(i, end), isKey(end) ? 'key' : 'string');
      } else if (here === '[' || here === '{') {
        depth++;
        add(here, 'plain');
      } else if (depth > 0 && (here === ']' || here === '}')) {
        depth--;
        add(here, 'plain');
      } else if (/\s/.test(here) || (depth > 0 && here === ',') || isColon(i) || (here === '-' && /^(\s|$)/.test(line.slice(end)))) {
        add(here, 'plain');
      } else {
        end = scalarEnd(i);
        const text = line.slice(i, end);
        add(text, kindOf(text, end));
      }
      i = end;
    }
    return result;
  }

  // ---- definition tree
  // A node is {text}, {entries: Map of key -> {from, to, value}} or {items: [{from, to, value}]}; `from`/`to` are line ranges.

  const NO_NAMES = { states: [], roles: [] };
  const contentOf = (line) => tokens(line, NO_NAMES).filter((t) => t.kind !== 'comment').map((t) => t.text).join('').trim();
  const unquote = (text) => text.replace(/^(["'])(.*)\1$/, '$2');

  // Flow text (`{...}`, `[...]`) has no lines of its own: every entry takes the range it is written in.
  function readFlow(parts, range) {
    const part = parts.shift() || '';
    if (part === '{') {
      const entries = new Map();
      while (parts.length && parts[0] !== '}') {
        const key = parts.shift();
        if (key === ',') continue;
        let value = { text: '' };
        if (parts[0] === ':') {
          parts.shift();
          // an empty value leaves the separator or the closing bracket for the loop
          if (![',', '}', ']'].includes(parts[0])) value = readFlow(parts, range);
        }
        entries.set(unquote(key.trim()), { from: range.from, to: range.to, value });
      }
      parts.shift();
      return { entries };
    }
    if (part === '[') {
      const items = [];
      while (parts.length && parts[0] !== ']') {
        if (parts[0] === ',') parts.shift();
        else items.push({ from: range.from, to: range.to, value: readFlow(parts, range) });
      }
      parts.shift();
      return { items };
    }
    return { text: unquote(part.trim()) };
  }

  const FLOW_PARTS = /"(?:[^"\\]|\\.)*"|'(?:[^']|'')*'|[{}[\],]|:(?=[\s,}\]]|$)|[^\s{}[\],:"'](?:[^{}[\],:]|:(?![\s,}\]]|$))*/g;

  // The value written after a key or a list dash: `head` on the first line, the lines up to `range.to` under it.
  function readValue(lines, head, range) {
    if (head === '') return readBlock(lines, range.from + 1, range.to);
    if (head.charAt(0) !== '{' && head.charAt(0) !== '[') return { text: unquote(head) };
    const text = [head, ...lines.slice(range.from + 1, range.to).map(contentOf)].join(' ');
    return readFlow(text.match(FLOW_PARTS), range);
  }

  function readBlock(lines, from, to) {
    let first = from;
    while (first < to && isSkipped(lines[first])) first++;
    if (first >= to) return { entries: new Map() };
    const depth = indentOf(lines[first]);
    const atDepth = [];
    for (let i = first; i < to; i++) {
      if (!isSkipped(lines[i]) && indentOf(lines[i]) === depth) atDepth.push(i);
    }
    if (isDash(lines[first])) {
      const items = atDepth.map((start) => {
        const range = { from: start, to: blockEnd(lines, start, to) };
        const head = contentOf(lines[start]).replace(/^-\s*/, '');
        if (keyOf(head) === null || head.charAt(0) === '{') return { ...range, value: readValue(lines, head, range) };
        // `- key: value` opens a mapping: read it with the dash blanked out
        const opened = lines.slice();
        opened[start] = opened[start].replace('-', ' ');
        return { ...range, value: readBlock(opened, start, range.to) };
      });
      return { items };
    }
    const entries = new Map();
    for (const start of atDepth) {
      const name = keyOf(lines[start]);
      if (name === null) continue;
      const range = { from: start, to: blockEnd(lines, start, to) };
      const head = contentOf(lines[start]).replace(/^(?:"(?:[^"\\]|\\.)*"|'[^']*'|[^:]*?)\s*:(?=\s|$)/, '').trim();
      entries.set(name, { ...range, value: readValue(lines, head, range) });
    }
    return { entries };
  }

  function readDocument(source) {
    const lines = linesOf(typeof source === 'string' ? source : '');
    return readBlock(lines, 0, lines.length);
  }

  const entriesOf = (node) => (node && node.entries) || new Map();
  const child = (node, ...path) => path.reduce((found, key) => found && entriesOf(found.value).get(key), { value: node });
  const textOf = (node, key) => {
    const entry = entriesOf(node).get(key);
    return entry ? entry.value.text : undefined;
  };
  const wordsOf = (node) => (node.items ? node.items.map((item) => item.value.text) : node.text ? [node.text] : []);

  // ---- owner of a line

  // The state, and the move when the line is in just one, that `line` (0-based) belongs to; null outside every state.
  function ownerAt(source, line) {
    const holds = ([, entry]) => line >= entry.from && line < entry.to;
    for (const [type, typeEntry] of entriesOf(child(readDocument(source), 'types')?.value)) {
      const state = [...entriesOf(child(typeEntry.value, 'states')?.value)].find(holds);
      if (!state) continue;
      const moves = [...entriesOf(child(state[1].value, 'actions')?.value)].filter(holds);
      return moves.length === 1 ? { type, state: state[0], trigger: moves[0][0] } : { type, state: state[0] };
    }
    return null;
  }

  // ---- rules a move takes from elsewhere, the way the loader merges them

  // Root `actions:` templates under a move, nearest first: `uses:` (else the template named like the trigger), then theirs.
  function templatesOf(doc, body, trigger) {
    const chain = [];
    let name = textOf(body, 'uses') || trigger;
    for (let found = child(doc, 'actions', name); found && !chain.some((t) => t.name === name); found = child(doc, 'actions', name)) {
      chain.push({ name, from: found.from, to: found.to, value: found.value });
      name = textOf(found.value, 'uses');
    }
    return chain;
  }

  // The value of an action key: the move's own, else the nearest template's.
  function keyValue(body, templates, key) {
    const holder = [body, ...templates.map((t) => t.value)].find((node) => entriesOf(node).has(key));
    return holder ? entriesOf(holder).get(key).value : undefined;
  }

  // A state is terminal when none of its own actions leaves it.
  function isTerminal(doc, stateName, state) {
    return [...entriesOf(child(state, 'actions')?.value)].every(([trigger, action]) => {
      const to = keyValue(action.value, templatesOf(doc, action.value, trigger), 'to');
      return !to || !to.text || to.text === stateName;
    });
  }

  // Whether a shared entry's `in` selects the state: names and class words, a list, or {class: word}; no `in` is every state.
  function selects(doc, stateName, state, entry) {
    const selector = entriesOf(entry).get('in');
    if (!selector) return true;
    const byClass = textOf(selector.value, 'class');
    return (byClass ? [byClass] : wordsOf(selector.value)).some((word) => {
      if (word === 'terminal') return isTerminal(doc, stateName, state);
      if (word === 'non-terminal') return !isTerminal(doc, stateName, state);
      if (word === 'satisfies-dependencies' || word === 'satisfies-siblings') return textOf(state, word) === 'true';
      return word === stateName;
    });
  }

  function expandRoles(doc, names) {
    return names.flatMap((name) => {
      if (name === 'claimers') return [];
      if (name === 'everyone') return wordsOf(child(doc, 'roles')?.value || {});
      const set = child(doc, 'role-sets', name);
      return set ? expandRoles(doc, wordsOf(set.value)) : [name];
    });
  }

  // Whether a `for:` shared entry adds its `if`/`do` to the move.
  function extendsMove(doc, stateName, state, trigger, body, templates, entry) {
    const kind = textOf(entry, 'for');
    if (!kind || !selects(doc, stateName, state, entry)) return false;
    const except = entriesOf(entry).get('except');
    if (except && wordsOf(except.value).some((name) => name === trigger || name === stateName + '/' + trigger)) return false;
    const value = (key) => keyValue(body, templates, key);
    if (value('side')?.text === 'true') return false;
    const to = value('to')?.text;
    if (kind === 'moves' && !to) return false;
    if (kind === 'leaving' && (!to || to === stateName)) return false;
    const roles = entriesOf(entry).get('roles');
    if (!roles) return true;
    const allowed = expandRoles(doc, wordsOf(roles.value));
    const own = expandRoles(doc, wordsOf(value('roles') || {}));
    return own.length > 0 && own.every((role) => allowed.includes(role));
  }

  function sharedLabel(entry) {
    const selector = entriesOf(entry).get('in');
    if (!selector) return 'shared > for: ' + textOf(entry, 'for');
    const byClass = textOf(selector.value, 'class');
    return 'shared > in: ' + (byClass || wordsOf(selector.value).join(', '));
  }

  // The state's `output:` entry, when the loader gives it to the move: an own block that is no release and has no `output`,
  // `lease` or `on` of its own or from a template.
  function stateOutput(stateName, state, trigger, own, templates) {
    const output = child(state, 'output');
    if (!own || !output || trigger === 'release') return null;
    if (['output', 'lease', 'on'].some((key) => keyValue(own.value, templates, key) !== undefined)) return null;
    return { label: 'states > ' + stateName + ' > output', from: output.from, to: output.to };
  }

  // The blocks a move is built from: {own, entry, layers, output, extensions}, the elsewhere ones as {label, from, to, value}; null when
  // the text has no such move. `layers` are what the action key resolves to, nearest first; `output` is the state's, when it
  // applies; `extensions` are `for:` entries. A move defined by a `shared:` entry has no own block; `entry` is that whole entry.
  function moveOf(source, typeName, stateName, trigger) {
    const doc = readDocument(source);
    const type = child(doc, 'types', typeName);
    const state = type && child(type.value, 'states', stateName);
    if (!state) return null;
    const shared = child(type.value, 'shared')?.value.items || [];
    const own = child(state.value, 'actions', trigger);
    let defined = null;
    let entry = null;
    for (const item of own ? [] : shared) {
      const action = child(item.value, 'actions', trigger);
      if (!action || !selects(doc, stateName, state.value, item.value)) continue;
      defined = { label: sharedLabel(item.value), ...action };
      entry = item;
    }
    const block = own || defined;
    if (!block) return null;
    const templates = templatesOf(doc, block.value, trigger);
    const extensions = shared
      .filter((item) => extendsMove(doc, stateName, state.value, trigger, block.value, templates, item.value))
      .map((item) => ({ label: sharedLabel(item.value), ...item }));
    const layers = [
      ...(defined ? [defined] : []),
      ...templates.map((t) => ({ label: 'actions > ' + t.name, from: t.from, to: t.to, value: t.value })),
    ];
    return { own, entry, layers, output: stateOutput(stateName, state.value, trigger, own, templates), extensions };
  }

  // Blocks elsewhere in the text that add to the move, as [{label, from, to}]: templates base first, then the state's output,
  // then `shared:` entries.
  function inherited(source, typeName, stateName, trigger) {
    const move = moveOf(source, typeName, stateName, trigger);
    if (!move) return [];
    const blocks = [...[...move.layers].reverse(), ...(move.output ? [move.output] : []), ...move.extensions];
    return blocks.map(({ label, from, to }) => ({ label, from, to }));
  }

  // Keys the loader appends layer on layer; for any other key the move's own, else the nearest template's, replaces the rest.
  const COMPOSED = ['if', 'do', 'effects'];

  // Lines that define one row of a move's card: the key `row` in the move's block and the blocks it inherits it from.
  function rowLines(source, typeName, stateName, trigger, row) {
    const move = moveOf(source, typeName, stateName, trigger);
    if (!move) return [];
    let found = [...(move.own ? [move.own] : []), ...move.layers, ...(COMPOSED.includes(row) ? move.extensions : [])]
      .map((block) => entriesOf(block.value).get(row))
      .filter(Boolean);
    if (!COMPOSED.includes(row)) found = found.slice(0, 1);
    if (row === 'output' && move.output) found = [move.output];
    return found.map(({ from, to }) => ({ from, to })).sort((a, b) => a.from - b.from);
  }

  globalThis.AwSource = { spans, opening, tokens, ownerAt, rowLines, inherited };
})();
