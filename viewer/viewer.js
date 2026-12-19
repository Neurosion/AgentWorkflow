// DOM shell of the workflow viewer. Logic lives in export-model.js and viewer-load.js.
// Every string from an export reaches the page through textContent only; classes and attributes carry all styling.
(function () {
  'use strict';

  const SHARE_TEXT = 'A picked file has no web address to share. Host the file and load it by address to share the view.';

  const $ = (id) => document.getElementById(id);
  const diagram = $('diagram');
  const svgNs = diagram.namespaceURI;

  const view = { workflow: null, type: null, state: null, address: null };
  let generation = 0;

  function el(tag, attrs, children) {
    const node = document.createElement(tag);
    return fill(node, attrs, children);
  }

  function svgEl(tag, attrs, children) {
    return fill(document.createElementNS(svgNs, tag), attrs, children);
  }

  function fill(node, attrs, children) {
    for (const key of Object.keys(attrs || {})) node.setAttribute(key, String(attrs[key]));
    for (const child of children || []) node.appendChild(typeof child === 'string' ? document.createTextNode(child) : child);
    return node;
  }

  const text = (tag, attrs, value) => {
    const node = el(tag, attrs);
    node.textContent = value;
    return node;
  };

  const svgText = (attrs, value) => {
    const node = svgEl('text', attrs);
    node.textContent = value;
    return node;
  };

  function show(node, shown) {
    if (shown) node.removeAttribute('hidden');
    else node.setAttribute('hidden', '');
  }

  function say(id, message) {
    const node = $(id);
    node.textContent = message || '';
    show(node, Boolean(message));
  }

  function typeOf(name) {
    return view.workflow.types.find((t) => t.name === name);
  }

  // Everything shown for a workflow goes at once; a failed load leaves nothing of the previous one.
  function clear() {
    view.workflow = null;
    view.type = null;
    view.state = null;
    show($('view'), false);
    show($('empty'), false);
    $('tabs').textContent = '';
    $('panel').textContent = '';
    diagram.textContent = '';
    say('notice', '');
  }

  function showError(source, problem) {
    clear();
    say('error', 'Could not load ' + source + ': ' + problem);
  }

  function syncAddress() {
    const search = AwLoad.writeQuery(location.search, {
      url: view.address === null ? undefined : view.address,
      type: view.type || undefined,
      state: view.state || undefined,
    });
    history.replaceState(null, '', location.pathname + search);
  }

  function syncShare() {
    const picked = view.workflow !== null && view.address === null;
    $('copy').disabled = view.workflow === null || picked;
    say('share', picked ? SHARE_TEXT : '');
  }

  function selectState(name) {
    view.state = name;
    drawDiagram();
    drawPanel();
    syncAddress();
  }

  function selectType(name) {
    view.type = name;
    view.state = typeOf(name).initial;
    drawTabs();
    drawType();
    syncAddress();
  }

  function drawTabs() {
    const tabs = $('tabs');
    tabs.textContent = '';
    for (const type of view.workflow.types) {
      const tab = text('button', { type: 'button', class: type.name === view.type ? 'tab selected' : 'tab' }, type.name);
      tab.addEventListener('click', () => selectType(type.name));
      tabs.appendChild(tab);
    }
  }

  function drawType() {
    const type = typeOf(view.type);
    const description = $('type-description');
    description.textContent = type.description || '';
    show(description, Boolean(type.description));
    drawDiagram();
    drawPanel();
  }

  function edgePath(edge, from, to) {
    const forward = edge.side === 'forward';
    const x = forward ? from.x + from.w : from.x;
    const y1 = from.y + from.h / 2;
    const y2 = to.y + to.h / 2;
    const dir = forward ? 1 : -1;
    const reach = from.name === to.name ? 50 : Math.min(80, 30 + Math.abs(y2 - y1) / 4);
    const yEnd = from.name === to.name ? y2 + 8 : y2;
    const bend = x + dir * reach;
    return { d: 'M' + x + ' ' + y1 + ' C' + bend + ' ' + y1 + ' ' + bend + ' ' + yEnd + ' ' + x + ' ' + yEnd, labelX: x + dir * (reach * 0.75 + 4), labelY: (y1 + yEnd) / 2, dir, tipX: x, tipY: yEnd };
  }

  function drawEdge(edge, byName) {
    const from = byName.get(edge.from);
    const to = byName.get(edge.to);
    const shape = edgePath(edge, from, to);
    const tip = svgEl('path', { class: 'arrow', d: 'M' + shape.tipX + ' ' + shape.tipY + ' l' + shape.dir * 9 + ' -4 l0 8 z' });
    const label = svgText({ class: 'edge-label ' + (shape.dir > 0 ? 'right' : 'left'), x: shape.labelX, y: shape.labelY }, edge.triggers.join(', '));
    label.addEventListener('click', () => selectState(edge.from));
    return [svgEl('path', { class: 'edge', d: shape.d }), tip, label];
  }

  function drawNode(node) {
    const classes = 'node' + (node.name === view.state ? ' selected' : '');
    const group = svgEl('g', { class: classes, tabindex: 0, role: 'button', 'aria-label': 'State ' + node.name }, [
      svgEl('rect', { class: 'box', x: node.x, y: node.y, width: node.w, height: node.h, rx: 4 }),
    ]);
    if (node.terminal) {
      group.appendChild(svgEl('rect', { class: 'inner', x: node.x + 4, y: node.y + 4, width: node.w - 8, height: node.h - 8, rx: 2 }));
    }
    group.appendChild(svgText({ class: 'label', x: node.x + node.w / 2, y: node.y + node.h / 2 }, node.name));
    if (node.initial) group.appendChild(svgText({ class: 'initial-mark', x: node.x + node.w / 2, y: node.y - 5 }, 'initial'));
    group.addEventListener('click', () => selectState(node.name));
    group.addEventListener('keydown', (event) => {
      if (event.key === 'Enter' || event.key === ' ') {
        event.preventDefault();
        selectState(node.name);
      }
    });
    return group;
  }

  function drawDiagram() {
    const shape = AwExport.layout(typeOf(view.type));
    const byName = new Map(shape.nodes.map((n) => [n.name, n]));
    diagram.textContent = '';
    diagram.setAttribute('width', shape.width);
    diagram.setAttribute('height', shape.height);
    diagram.setAttribute('viewBox', '0 0 ' + shape.width + ' ' + shape.height);
    for (const edge of shape.edges) for (const part of drawEdge(edge, byName)) diagram.appendChild(part);
    for (const node of shape.nodes) diagram.appendChild(drawNode(node));
  }

  function listItem(label, title, description) {
    const parts = [label].concat(title ? [title] : [], description ? [description] : []);
    return text('li', {}, parts.join(' - '));
  }

  function drawMove(move) {
    const target = move.to !== undefined ? move.to : move.returns ? 'returns to the state it came from' : 'stays';
    const box = el('div', { class: 'move' }, [text('h3', {}, move.trigger + ' -> ' + target)]);
    if (move.on) box.appendChild(text('p', {}, 'on ' + move.on));
    box.appendChild(text('p', { class: 'muted' }, 'roles: ' + move.roles.join(', ')));
    if (move.description) box.appendChild(text('p', {}, move.description));
    if (move.lease) box.appendChild(text('p', { class: 'muted' }, 'lease: ' + move.lease));
    const lists = [
      ['submits', move.fields.map((f) => listItem(f.name, f.title, f.description))],
      ['writes parts', move.writes.map((w) => listItem(w.part, w.title, w.description))],
      ['files', move.files.map((f) => text('li', {}, f))],
      ['guards', move.steps.guards.map((s) => text('li', {}, s))],
      ['before', move.steps.before.map((s) => text('li', {}, s))],
      ['do', move.steps.do.map((s) => text('li', {}, s))],
      ['after', move.steps.after.map((s) => text('li', {}, s))],
    ];
    for (const [title, items] of lists) {
      if (items.length === 0) continue;
      box.appendChild(text('p', { class: 'muted' }, title + ':'));
      box.appendChild(el('ul', {}, items));
    }
    return box;
  }

  function drawPanel() {
    const panel = $('panel');
    const detail = AwExport.stateDetail(view.workflow, view.type, view.state);
    panel.textContent = '';
    panel.appendChild(text('h2', {}, detail.name));
    if (detail.initial) panel.appendChild(text('span', { class: 'tag' }, 'initial'));
    if (detail.terminal) panel.appendChild(text('span', { class: 'tag' }, 'terminal'));
    if (detail.description) panel.appendChild(text('p', {}, detail.description));
    if (detail.moves.length === 0) panel.appendChild(text('p', { class: 'muted' }, 'No moves out of this state.'));
    for (const move of detail.moves) panel.appendChild(drawMove(move));
  }

  // Picks the type and state a share link names; an unknown name falls back and is noted, never an error.
  function select(workflow, wantType, wantState) {
    const notes = [];
    let type = wantType ? workflow.types.find((t) => t.name === wantType) : undefined;
    const known = type !== undefined;
    if (wantType && !known) notes.push('type ' + wantType + ' not in this workflow');
    if (!known) type = workflow.types[0];
    let state = type.initial;
    if (wantState && (known || !wantType)) {
      if (type.states.some((s) => s.name === wantState)) state = wantState;
      else notes.push('state ' + wantState + ' not in type ' + type.name);
    }
    return { type: type.name, state, notes };
  }

  function showWorkflow(workflow, address, wanted) {
    clear();
    const chosen = select(workflow, wanted.type, wanted.state);
    view.workflow = workflow;
    view.address = address;
    view.type = chosen.type;
    view.state = chosen.state;
    $('wf-id').textContent = workflow.id;
    $('wf-roles').textContent = 'roles: ' + workflow.roles.join(', ');
    say('error', '');
    say('notice', chosen.notes.join('. '));
    show($('view'), true);
    drawTabs();
    drawType();
    syncShare();
    syncAddress();
  }

  function finish(token, address, wanted, loaded) {
    if (token !== generation) return;
    if (!loaded.ok) {
      showError(loaded.error.source, loaded.error.problem);
      view.address = null;
      syncShare();
      return;
    }
    const parsed = AwExport.parse(loaded.text, loaded.source);
    if (!parsed.ok) {
      showError(parsed.error.source, parsed.error.problem);
      syncShare();
      return;
    }
    showWorkflow(parsed.workflow, address, wanted);
  }

  function loadAddress(address, wanted) {
    const token = ++generation;
    say('error', '');
    $('address').value = address;
    AwLoad.fetchText(address, location.href, (url, init) => fetch(url, init)).then((loaded) => finish(token, address, wanted, loaded));
  }

  function loadFile(file) {
    const token = ++generation;
    say('error', '');
    $('address').value = '';
    AwLoad.readFile(file).then((loaded) => finish(token, null, {}, loaded));
  }

  $('open').addEventListener('click', () => $('file').click());
  $('file').addEventListener('change', (event) => {
    const file = event.target.files && event.target.files[0];
    event.target.value = '';
    if (file) loadFile(file);
  });
  $('load').addEventListener('click', () => {
    const address = $('address').value.trim();
    if (address) loadAddress(address, {});
  });
  $('address').addEventListener('keydown', (event) => {
    if (event.key === 'Enter') $('load').click();
  });
  $('copy').addEventListener('click', () => {
    if (navigator.clipboard) navigator.clipboard.writeText(location.href);
  });

  document.addEventListener('dragover', (event) => {
    event.preventDefault();
    document.body.classList.add('drop-target');
  });
  document.addEventListener('dragleave', (event) => {
    if (event.relatedTarget === null) document.body.classList.remove('drop-target');
  });
  document.addEventListener('drop', (event) => {
    event.preventDefault();
    document.body.classList.remove('drop-target');
    const file = event.dataTransfer && event.dataTransfer.files && event.dataTransfer.files[0];
    if (file) loadFile(file);
  });

  syncShare();
  const query = AwLoad.readQuery(location.search);
  if (query.url) loadAddress(query.url, query);
})();
