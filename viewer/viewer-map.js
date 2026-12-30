// SVG map of the viewer: type regions with their states, lines between types, role marks, legend, zoom, pan, fit, focus zoom and the PNG.
// Classic script: file:// blocks ES modules, so it publishes one global. Reads a laid-out drawing from AwGraph.layout and a view state from AwNav.
// Every export string reaches the page through textContent or canvas fillText; colours and shapes come from CSS classes, never inline style.
(function () {
  'use strict';

  const KINDS = ['creates', 'runs', 'checks'];
  const KIND_LABEL = { creates: 'Creates', runs: 'Runs', checks: 'Checks' };
  // The PNG is painted on a canvas, which cannot read the page's CSS: these mirror the `.line-*` rules in viewer.css.
  const KIND_PAINT = {
    creates: { colour: '#2563eb', dash: [] },
    runs: { colour: '#d9730d', dash: [8, 4] },
    checks: { colour: '#7c3aed', dash: [2, 4] },
  };
  const REGION_BAR = 26;
  const FIT_START_MAX = 1.1;
  const FOCUS_MAX = 1.3;
  const DRAG_PX = 4;
  const IMAGE_SIDE_MAX = 16000;
  const IMAGE_PIXELS_MAX = 6e7;
  const IMAGE_SCALE_MAX = 2;
  const KEY_H = 34;
  // Same font as `.edge .trigger` and `.wire .act` in viewer.css.
  const LABEL_FONT = '11px Consolas, monospace';

  // Per pane: zoom, the drawing and handlers of the last render, the picked line.
  const views = new WeakMap();
  const stateKey = (type, state) => type + '/' + state;

  const clamp = (zoom) => Math.min(globalThis.AwGraph.ZOOM_MAX, Math.max(globalThis.AwGraph.ZOOM_MIN, zoom));

  function viewOf(pane, workflow) {
    let view = views.get(pane);
    if (!view || view.workflow !== workflow) {
      view = { workflow, drawing: null, zoom: null, line: null, nav: null, handlers: {}, svg: null, bound: view ? view.bound : false };
      views.set(pane, view);
    }
    return view;
  }

  // ---- drawing helpers

  function builder(svg) {
    const ns = svg.namespaceURI;
    return (tag, attrs, text) => {
      const node = document.createElementNS(ns, tag);
      for (const key of Object.keys(attrs || {})) node.setAttribute(key, String(attrs[key]));
      if (text !== undefined) node.textContent = text;
      return node;
    };
  }

  // Roles acting in a state, in workflow role order.
  function actorsOf(workflow, analysis, state) {
    const acting = new Set();
    for (const index of globalThis.AwGraph.actingIn(analysis, state)) {
      for (const role of Array.isArray(state.moves[index].roles) ? state.moves[index].roles : []) acting.add(role);
    }
    return workflow.roles.filter((role) => acting.has(role));
  }

  function rolesIn(workflow, typeName) {
    const found = new Set();
    for (const type of workflow.types) {
      if (typeName && type.name !== typeName) continue;
      const analysis = globalThis.AwGraph.analyze(type);
      for (const state of type.states) for (const role of actorsOf(workflow, analysis, state)) found.add(role);
    }
    return workflow.roles.filter((role) => found.has(role));
  }

  // What each state box says it creates, runs and checks, as plain text; a line kind turned off takes its words with it.
  function linkWords(workflow, hidden) {
    const word = (piece) => (piece.type === undefined ? piece.text : globalThis.AwDetail.typeText(workflow, piece.type));
    return (typeName, stateName) => globalThis.AwGuide.stateLinks(workflow, typeName, stateName, hidden).map((link) => link.pieces.map(word).join(''));
  }

  // ---- lit state

  // The selection the map dims around, or null when nothing is dimmed.
  function baseSelection(view) {
    const nav = view.nav;
    if (view.line !== null) return { line: view.line, roles: [] };
    if (!nav.dimming && nav.roles.length === 0 && nav.part === null) return null;
    const sel = { roles: nav.roles.slice() };
    if (nav.type !== null) sel.type = nav.type;
    if (nav.state !== null) sel.state = nav.state;
    if (nav.move !== null) sel.move = nav.move;
    if (nav.part !== null) sel.part = nav.part;
    return sel;
  }

  function paint(view, selection) {
    const svg = view.svg;
    const lit = selection ? globalThis.AwGraph.lit(view.workflow, selection) : null;
    const active = lit !== null && lit.active;
    svg.classList.toggle('dimmed', active);
    const own = selection && selection.line === undefined && !selection.part && selection.roles.length === 0 && selection.state !== undefined;
    const ownKey = own ? stateKey(selection.type, selection.state) : null;
    const prefixes = new Set();
    if (active) for (const key of lit.states) prefixes.add(key.slice(0, key.indexOf('/')));
    for (const node of svg.querySelectorAll('.node')) node.classList.toggle('lit', active && lit.states.has(node.getAttribute('data-key')));
    for (const region of svg.querySelectorAll('.region')) {
      const type = region.getAttribute('data-type');
      const closedHit = region.classList.contains('closed') && prefixes.has(type);
      region.classList.toggle('lit', active && (closedHit || (!region.classList.contains('closed') && prefixes.has(type))));
    }
    for (const edge of svg.querySelectorAll('.edge')) {
      const from = stateKey(edge.getAttribute('data-type'), edge.getAttribute('data-from'));
      const to = stateKey(edge.getAttribute('data-type'), edge.getAttribute('data-to'));
      const on = active && (own ? from === ownKey || to === ownKey : lit.states.has(from) && lit.states.has(to));
      edge.classList.toggle('lit', on);
    }
    for (const wire of svg.querySelectorAll('.wire')) {
      const members = wire.getAttribute('data-lines').split(',').map(Number);
      wire.classList.toggle('lit', active && members.some((i) => lit.lines.has(i)));
    }
  }

  const repaint = (view) => paint(view, baseSelection(view));

  // ---- the map

  function addRegion(make, parent, view, region) {
    const type = view.workflow.types.find((t) => t.name === region.type);
    const nav = view.nav;
    const classes = 'region ' + (region.open ? 'open' : 'closed') + (nav.type === region.type ? ' selected' : '');
    const group = make('g', { class: classes, 'data-type': region.type });
    group.append(make('rect', { class: 'frame', x: region.x, y: region.y, width: region.width, height: region.height }));
    const head = make('g', { class: 'head', tabindex: 0, role: 'button', 'aria-expanded': region.open ? 'true' : 'false', 'aria-label': 'Type ' + globalThis.AwDetail.typeText(view.workflow, region.type) });
    head.append(make('rect', { class: 'bar', x: region.x, y: region.y, width: region.width, height: REGION_BAR }));
    head.append(make('text', { class: 'name', x: region.x + 8, y: region.y + 18 }, (region.open ? '\u25BE ' : '\u25B8 ') + globalThis.AwDetail.typeText(view.workflow, region.type)));
    const toggle = () => view.handlers.region && view.handlers.region(region.type);
    head.addEventListener('click', toggle);
    head.addEventListener('keydown', (event) => {
      if (event.key !== 'Enter' && event.key !== ' ') return;
      event.preventDefault();
      toggle();
    });
    group.append(head);
    if (!region.open && type) {
      const ends = type.states.filter((s) => s.terminal).map((s) => s.name);
      group.append(make('text', { class: 'sm', x: region.x + 8, y: region.y + 50 }, globalThis.AwGraph.shorten('starts ' + type.initial, globalThis.AwGraph.LABEL_MAX)));
      if (ends.length > 0) group.append(make('text', { class: 'sm', x: region.x + 8, y: region.y + 66 }, globalThis.AwGraph.shorten('ends ' + ends.join(', '), globalThis.AwGraph.LABEL_MAX)));
    }
    parent.append(group);
  }

  function addEdge(make, parent, edge) {
    const group = make('g', { class: 'edge', 'data-type': edge.type, 'data-from': edge.from, 'data-to': edge.to });
    group.append(make('path', { class: 'route', d: edge.path, 'marker-end': 'url(#mk-move)' }));
    for (const label of edge.labels) {
      const at = globalThis.AwGraph.labelAt(label);
      const text = make('text', { class: 'trigger', x: at.x, y: at.y }, label.text);
      text.append(make('title', {}, label.full));
      group.append(text);
    }
    parent.append(group);
  }

  function addNode(make, parent, view, node, analyses) {
    const type = view.workflow.types.find((t) => t.name === node.type);
    const state = type.states.find((s) => s.name === node.state);
    const nav = view.nav;
    const key = stateKey(node.type, node.state);
    const selected = nav.type === node.type && nav.state === node.state;
    const classes = 'node' + (state.terminal ? ' end' : '') + (type.initial === state.name ? ' start' : '') + (selected ? ' selected' : '');
    const group = make('g', { class: classes, 'data-key': key, tabindex: 0, role: 'button', 'aria-label': 'State ' + node.state });
    group.append(make('rect', { class: 'box', x: node.x, y: node.y, width: node.width, height: node.height, rx: 3 }));
    group.append(make('text', { class: 'label', x: node.x + node.width / 2, y: node.y + node.nameDy }, node.state));
    for (const row of node.rows) group.append(make('text', { class: 'does', x: node.x + node.width / 2, y: node.y + row.dy }, row.text));
    if (state.terminal || type.initial === state.name) {
      group.append(make('text', { class: 'tag', x: node.x + node.width - 6, y: node.y + 13 }, state.terminal ? 'end' : 'start'));
    }
    const acting = actorsOf(view.workflow, analyses.get(type.name), state);
    globalThis.AwDetail.roleWords(view.workflow, type.name, { roles: acting }).roles.forEach((role, i) => {
      const look = globalThis.AwGraph.roleStyle(view.workflow, role);
      const glyph = make('text', { class: 'glyph role-c' + look.index, x: node.x + 7 + i * 13, y: node.y + 14 }, look.shape);
      glyph.append(make('title', {}, role));
      group.append(glyph);
    });
    const choose = () => view.handlers.state && view.handlers.state(node.type, node.state);
    group.addEventListener('click', (event) => {
      event.stopPropagation();
      view.line = null;
      choose();
    });
    group.addEventListener('dblclick', (event) => {
      event.stopPropagation();
      if (view.handlers.focus) view.handlers.focus(node.type, node.state);
    });
    group.addEventListener('keydown', (event) => {
      if (event.key !== 'Enter' && event.key !== ' ') return;
      event.preventDefault();
      view.line = null;
      choose();
    });
    group.addEventListener('pointerenter', () => paint(view, { type: node.type, state: node.state, roles: [] }));
    group.addEventListener('pointerleave', () => repaint(view));
    parent.append(group);
  }

  // Lines of one kind that share a route draw once; the picked index is the first of the group.
  function addWires(make, parent, view, drawing, hidden) {
    const groups = new Map();
    for (const line of drawing.lines) {
      if (hidden.includes(line.kind)) continue;
      const key = line.kind + '\u0000' + line.path;
      const group = groups.get(key) || { kind: line.kind, line, members: [], triggers: [] };
      groups.set(key, group);
      group.members.push(line.index);
      if (!group.triggers.includes(line.trigger)) group.triggers.push(line.trigger);
    }
    for (const group of groups.values()) {
      const first = group.members[0];
      const line = group.line;
      const wire = make('g', { class: 'wire line-' + group.kind, 'data-lines': group.members.join(','), 'data-kind': group.kind });
      const typeName = (name) => globalThis.AwDetail.typeText(view.workflow, name);
      const tip = typeName(line.type) + ' \u2192 ' + typeName(line.toType) + '\n' + KIND_LABEL[group.kind].toLowerCase() + ': ' + group.triggers.join(', ');
      const route = make('path', { class: 'route', d: line.path, 'marker-end': 'url(#mk-' + group.kind + ')' });
      const touch = make('path', { class: 'touch', d: line.path });
      route.append(make('title', {}, tip));
      wire.append(route, touch);
      const at = globalThis.AwGraph.labelAt(line.label);
      const caption = make('text', { class: 'act', x: at.x, y: at.y }, line.label.text);
      caption.append(make('title', {}, line.label.full));
      wire.append(caption);
      wire.addEventListener('click', (event) => {
        event.stopPropagation();
        view.line = first;
        repaint(view);
        if (view.handlers.line) view.handlers.line(first);
      });
      wire.addEventListener('pointerenter', () => paint(view, { line: first, roles: [] }));
      wire.addEventListener('pointerleave', () => repaint(view));
      parent.append(wire);
    }
  }

  function markers(make) {
    const defs = make('defs', {});
    for (const id of ['move'].concat(KINDS)) {
      const marker = make('marker', { id: 'mk-' + id, class: 'mk-' + id, viewBox: '0 0 10 10', refX: 9, refY: 5, markerWidth: 9, markerHeight: 9, markerUnits: 'userSpaceOnUse', orient: 'auto' });
      marker.append(make('path', { d: 'M0 0 L10 5 L0 10 z' }));
      defs.append(marker);
    }
    return defs;
  }

  function sizeTo(view, zoom) {
    view.zoom = zoom;
    view.svg.setAttribute('width', String(view.drawing.width * zoom));
    view.svg.setAttribute('height', String(view.drawing.height * zoom));
  }

  function fitZoom(pane, drawing, most) {
    const cw = pane.clientWidth;
    const ch = pane.clientHeight;
    if (!(cw > 0) || !(ch > 0) || !(drawing.width > 0) || !(drawing.height > 0)) return 1;
    return clamp(Math.min(most, cw / drawing.width, ch / drawing.height));
  }

  // What the map rebuilds each paint, keyed so a fade can tell the old part from the new one. `faded` is the dimmed look: dimmed map and not lit.
  const PARTS = '.sheet .node, .sheet .region, .sheet .edge, .sheet .wire';
  function partKey(node) {
    const get = (name) => node.getAttribute(name);
    const kind = ['node', 'region', 'edge', 'wire'].find((name) => node.classList.contains(name));
    const id = kind === 'node' ? get('data-key') : kind === 'region' ? get('data-type') : kind === 'edge' ? [get('data-type'), get('data-from'), get('data-to')].join('/') : get('data-lines');
    return id ? kind + ':' + id : '';
  }
  function partFlags(node) {
    const flags = [];
    if (node.classList.contains('selected')) flags.push('selected');
    const map = node.closest ? node.closest('svg') : null;
    if (map && map.classList.contains('dimmed') && !node.classList.contains('lit')) flags.push('faded');
    return flags;
  }

  // svg: the map element inside a scrolling pane; workflow: normalized export; nav: AwNav state; drawing: AwGraph.layout result.
  // handlers: { state(type, state), focus(type, state), line(index), region(type), background() }.
  function render(svg, workflow, nav, drawing, handlers) {
    const pane = svg.parentElement;
    const view = viewOf(pane, workflow);
    view.svg = svg;
    view.drawing = drawing;
    view.nav = nav;
    view.handlers = handlers || {};
    const make = builder(svg);
    const kept = globalThis.AwMotion.carry(svg, PARTS, partKey, partFlags);
    while (svg.firstChild) svg.removeChild(svg.firstChild);
    svg.setAttribute('viewBox', '0 0 ' + drawing.width + ' ' + drawing.height);
    svg.append(markers(make));
    const analyses = new Map(workflow.types.map((type) => [type.name, globalThis.AwGraph.analyze(type)]));
    const layer = make('g', { class: 'sheet' });
    svg.append(layer);
    for (const region of drawing.regions) addRegion(make, layer, view, region);
    for (const edge of drawing.edges) addEdge(make, layer, edge);
    for (const node of drawing.nodes) addNode(make, layer, view, node, analyses);
    addWires(make, layer, view, drawing, nav.hidden);
    if (view.zoom === null) sizeTo(view, fitZoom(pane, drawing, FIT_START_MAX));
    else sizeTo(view, view.zoom);
    bindPan(pane, view);
    repaint(view);
    globalThis.AwMotion.mark(svg, kept, PARTS, partKey, partFlags);
  }

  // ---- zoom, pan, fit, focus

  function bindPan(pane, view) {
    if (view.bound) return;
    view.bound = true;
    pane.classList.add('map-pane');
    let drag = null;
    pane.addEventListener('pointerdown', (event) => {
      if (event.button !== 0) return;
      const current = views.get(pane);
      if (!current || event.target.closest('.node, .head, .wire')) return;
      drag = { x: event.clientX, y: event.clientY, left: pane.scrollLeft, top: pane.scrollTop, moved: false, id: event.pointerId };
    });
    pane.addEventListener('pointermove', (event) => {
      if (!drag || event.pointerId !== drag.id) return;
      const dx = event.clientX - drag.x;
      const dy = event.clientY - drag.y;
      if (!drag.moved && Math.abs(dx) < DRAG_PX && Math.abs(dy) < DRAG_PX) return;
      if (!drag.moved) {
        drag.moved = true;
        pane.setPointerCapture(event.pointerId);
        pane.classList.add('dragging');
      }
      pane.scrollLeft = drag.left - dx;
      pane.scrollTop = drag.top - dy;
    });
    const end = (event) => {
      if (!drag || event.pointerId !== drag.id) return;
      const finished = drag;
      drag = null;
      pane.classList.remove('dragging');
      if (finished.moved) return;
      const current = views.get(pane);
      if (!current || event.type === 'pointercancel') return;
      current.line = null;
      repaint(current);
      if (current.handlers.background) current.handlers.background();
    };
    pane.addEventListener('pointerup', end);
    pane.addEventListener('pointercancel', end);
  }

  // One zoom step (factor 1.2, clamped), keeping the pane centre where it was.
  function zoomBy(pane, direction) {
    const view = views.get(pane);
    if (!view || !view.drawing) return;
    const old = view.zoom;
    const next = globalThis.AwGraph.zoomStep(old, direction);
    if (next === old) return;
    const cx = (pane.scrollLeft + pane.clientWidth / 2) / old;
    const cy = (pane.scrollTop + pane.clientHeight / 2) / old;
    sizeTo(view, next);
    pane.scrollLeft = cx * next - pane.clientWidth / 2;
    pane.scrollTop = cy * next - pane.clientHeight / 2;
  }

  // Whole map visible in the pane.
  function fit(pane) {
    const view = views.get(pane);
    if (!view || !view.drawing) return;
    sizeTo(view, fitZoom(pane, view.drawing, globalThis.AwGraph.ZOOM_MAX));
    pane.scrollLeft = 0;
    pane.scrollTop = 0;
  }

  // Zoom so `box` (drawing coordinates) fills the pane, centred.
  function zoomTo(pane, box) {
    const view = views.get(pane);
    if (!view || !view.drawing) return;
    const cw = pane.clientWidth;
    const ch = pane.clientHeight;
    const wanted = cw > 0 && ch > 0 && box.width > 0 && box.height > 0 ? Math.min(FOCUS_MAX, cw / box.width, ch / box.height) : 1;
    const zoom = clamp(wanted);
    sizeTo(view, zoom);
    pane.scrollLeft = (box.x + box.width / 2) * zoom - cw / 2;
    pane.scrollTop = (box.y + box.height / 2) * zoom - ch / 2;
  }

  // The saved view that AwNav.focus keeps: { zoom, left, top }.
  function currentView(pane) {
    const view = views.get(pane);
    return { zoom: view && view.zoom !== null ? view.zoom : 1, left: pane.scrollLeft, top: pane.scrollTop };
  }

  function restoreView(pane, saved) {
    const view = views.get(pane);
    if (!view || !view.drawing || !saved) return;
    sizeTo(view, clamp(saved.zoom));
    pane.scrollLeft = saved.left;
    pane.scrollTop = saved.top;
  }

  // Drops the picked line, so the map dims around the view state again.
  function clearLine(pane) {
    const view = views.get(pane);
    if (!view || view.line === null) return;
    view.line = null;
    if (view.svg) repaint(view);
  }

  function clear(svg) {
    const pane = svg.parentElement;
    if (pane) views.delete(pane);
    while (svg.firstChild) svg.removeChild(svg.firstChild);
    svg.removeAttribute('viewBox');
    svg.removeAttribute('width');
    svg.removeAttribute('height');
  }

  // ---- legend

  function button(className, text, onClick) {
    const node = document.createElement('button');
    node.type = 'button';
    node.className = className;
    node.textContent = text;
    node.addEventListener('click', onClick);
    return node;
  }

  // box: an element to fill. handlers: { kind(kind), role(role), showAll() }. Lines first, then the roles acting in the shown type.
  function legend(box, workflow, nav, handlers) {
    const kept = globalThis.AwMotion.carry(box, '.role-btn', roleKey, roleFlags);
    while (box.firstChild) box.removeChild(box.firstChild);
    const heading = (text) => {
      const node = document.createElement('div');
      node.className = 'legend-head';
      node.textContent = text;
      return node;
    };
    const kinds = document.createElement('div');
    kinds.className = 'kinds';
    for (const kind of KINDS) {
      const label = document.createElement('label');
      label.className = 'kind';
      const tick = document.createElement('input');
      tick.type = 'checkbox';
      tick.checked = !nav.hidden.includes(kind);
      tick.addEventListener('change', () => handlers.kind && handlers.kind(kind));
      const sample = document.createElement('i');
      sample.className = 'key key-' + kind;
      label.append(tick, sample, document.createTextNode(KIND_LABEL[kind]));
      kinds.append(label);
    }
    const roles = document.createElement('div');
    roles.className = 'rolelist';
    for (const role of globalThis.AwDetail.roleWords(workflow, nav.type, { roles: rolesIn(workflow, nav.type) }).roles) {
      const look = globalThis.AwGraph.roleStyle(workflow, role);
      const picked = nav.roles.includes(role);
      const mode = picked ? ' on' : nav.roles.length > 0 ? ' off' : '';
      const item = button('role-btn role-c' + look.index + mode, '', () => handlers.role && handlers.role(role));
      const glyph = document.createElement('span');
      glyph.className = 'glyph';
      glyph.textContent = look.shape;
      item.append(glyph, document.createTextNode(' ' + role));
      item.setAttribute('aria-pressed', picked ? 'true' : 'false');
      item.setAttribute('data-role', role);
      roles.append(item);
    }
    const all = button('role-all', 'Show all roles', () => handlers.showAll && handlers.showAll());
    all.id = 'show-all-roles';
    all.hidden = nav.roles.length === 0;
    roles.append(all);
    box.append(heading('Lines'), kinds, heading('Roles'), roles);
    globalThis.AwMotion.mark(box, kept, '.role-btn', roleKey, roleFlags);
  }

  const roleKey = (node) => node.getAttribute('data-role');
  const roleFlags = (node) => (node.classList.contains('on') ? ['on'] : []);

  // ---- PNG, painted from the layout geometry

  function arrowhead(ctx, points, colour) {
    if (points.length < 2) return;
    const a = points[points.length - 2];
    const b = points[points.length - 1];
    const angle = Math.atan2(b.y - a.y, b.x - a.x);
    ctx.save();
    ctx.setLineDash([]);
    ctx.fillStyle = colour;
    ctx.beginPath();
    ctx.moveTo(b.x, b.y);
    ctx.lineTo(b.x - 9 * Math.cos(angle - 0.4), b.y - 9 * Math.sin(angle - 0.4));
    ctx.lineTo(b.x - 9 * Math.cos(angle + 0.4), b.y - 9 * Math.sin(angle + 0.4));
    ctx.closePath();
    ctx.fill();
    ctx.restore();
  }

  function stroke(ctx, d, colour, width, dash) {
    ctx.save();
    ctx.strokeStyle = colour;
    ctx.lineWidth = width;
    ctx.setLineDash(dash);
    ctx.stroke(new Path2D(d));
    ctx.restore();
  }

  function text(ctx, value, x, y, font, colour, align, baseline) {
    ctx.font = font;
    ctx.fillStyle = colour;
    ctx.textAlign = align || 'left';
    ctx.textBaseline = baseline || 'alphabetic';
    ctx.fillText(value, x, y);
  }

  function paintKey(ctx, width, hidden, sourceFile) {
    ctx.fillStyle = '#ffffff';
    ctx.fillRect(0, -KEY_H, width, KEY_H);
    const font = '13px "Segoe UI", system-ui, sans-serif';
    text(ctx, sourceFile, 12, -12, 'bold ' + font, '#111827');
    ctx.font = 'bold ' + font;
    let x = 24 + ctx.measureText(sourceFile).width;
    for (const kind of KINDS.filter((k) => !hidden.includes(k))) {
      const paintOf = KIND_PAINT[kind];
      stroke(ctx, 'M' + x + ' -16 H' + (x + 30), paintOf.colour, 2, paintOf.dash);
      text(ctx, KIND_LABEL[kind], x + 36, -12, font, '#111827');
      ctx.font = font;
      x += 56 + ctx.measureText(KIND_LABEL[kind]).width;
    }
  }

  function paintDrawing(ctx, drawing, hidden, workflow) {
    for (const region of drawing.regions) {
      ctx.fillStyle = '#fafbfd';
      ctx.fillRect(region.x, region.y, region.width, region.height);
      ctx.strokeStyle = '#8892a6';
      ctx.lineWidth = 1.2;
      ctx.strokeRect(region.x, region.y, region.width, region.height);
      ctx.fillStyle = '#e4e8f2';
      ctx.fillRect(region.x, region.y, region.width, REGION_BAR);
      text(ctx, (region.open ? '\u25BE ' : '\u25B8 ') + globalThis.AwDetail.typeText(workflow, region.type), region.x + 8, region.y + 18, 'bold 13px "Segoe UI", system-ui, sans-serif', '#111827');
    }
    for (const edge of drawing.edges) {
      stroke(ctx, edge.path, '#7c879d', 1.2, []);
      arrowhead(ctx, edge.points, '#7c879d');
      for (const label of edge.labels) {
        const at = globalThis.AwGraph.labelAt(label);
        text(ctx, label.text, at.x, at.y, LABEL_FONT, '#3d4659', 'center', 'middle');
      }
    }
    for (const node of drawing.nodes) {
      ctx.fillStyle = '#ffffff';
      ctx.fillRect(node.x, node.y, node.width, node.height);
      ctx.strokeStyle = '#8892a6';
      ctx.lineWidth = 1.5;
      ctx.strokeRect(node.x, node.y, node.width, node.height);
      text(ctx, node.state, node.x + node.width / 2, node.y + node.nameDy, 'bold 13px "Segoe UI", system-ui, sans-serif', '#111827', 'center');
      for (const row of node.rows) text(ctx, row.text, node.x + node.width / 2, node.y + row.dy, '11px "Segoe UI", system-ui, sans-serif', '#3d4659', 'center');
    }
    const drawn = new Set();
    for (const line of drawing.lines) {
      if (hidden.includes(line.kind) || drawn.has(line.kind + line.path)) continue;
      drawn.add(line.kind + line.path);
      const paintOf = KIND_PAINT[line.kind];
      stroke(ctx, line.path, paintOf.colour, 1.6, paintOf.dash);
      arrowhead(ctx, line.points, paintOf.colour);
      const at = globalThis.AwGraph.labelAt(line.label);
      text(ctx, line.label.text, at.x, at.y, LABEL_FONT, paintOf.colour, 'center', 'middle');
    }
  }

  // The map and the line key, with turned-off line kinds left out of the key and the lines.
  // -> Promise<Blob> (image/png). Nothing goes through an image element, so the page needs no data: or blob: image source.
  function picture(drawing, hidden, sourceFile, workflow) {
    const width = Math.max(drawing.width, 520);
    const height = drawing.height + KEY_H;
    const scale = Math.min(IMAGE_SCALE_MAX, IMAGE_SIDE_MAX / width, IMAGE_SIDE_MAX / height, Math.sqrt(IMAGE_PIXELS_MAX / (width * height)));
    const canvas = document.createElement('canvas');
    canvas.width = Math.max(1, Math.floor(width * scale));
    canvas.height = Math.max(1, Math.floor(height * scale));
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = '#ffffff';
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.scale(scale, scale);
    ctx.translate(0, KEY_H);
    paintKey(ctx, width, hidden, sourceFile);
    paintDrawing(ctx, drawing, hidden, workflow);
    return new Promise((resolve, reject) => {
      canvas.toBlob((blob) => (blob ? resolve(blob) : reject(new Error('image too large to capture'))), 'image/png');
    });
  }

  globalThis.AwMap = { linkWords, render, legend, fit, zoomBy, zoomTo, currentView, restoreView, picture, clear, clearLine, actorsOf, KIND_PAINT };
})();
