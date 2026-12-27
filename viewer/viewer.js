// DOM shell of the workflow viewer. Logic lives in export-model.js, viewer-graph.js, viewer-detail.js, viewer-nav.js and viewer-load.js;
// the SVG map lives in viewer-map.js. Every string from an export reaches the page through textContent only, and classes carry all looks.
(function () {
  'use strict';

  const SHARE_TEXT = 'A picked file has no web address to share. Host the file and load it by address to share the view.';
  const SOURCE_ROWS_MAX = 20000;
  const PANE_IDS = ['diagram', 'details', 'source'];
  const PANE_SHARES = [6.4, 3.2, 2.4];
  const KIND_LABEL = { forward: 'Forward', 'send back': 'Send back', pause: 'Pause', ending: 'Ending', stay: 'Stay' };
  const KIND_CLASS = { forward: 'k-forward', 'send back': 'k-back', pause: 'k-pause', ending: 'k-ending', stay: 'k-stay', universal: 'k-any' };

  const $ = (id) => document.getElementById(id);
  const svg = $('diagram');
  const mapPane = $('map');

  // What the page shows: the loaded workflow, the view state of AwNav, the last layout and the pane arrangement.
  const view = blank();
  let generation = 0;
  let drawToken = 0;
  const shares = new CSSStyleSheet();
  document.adoptedStyleSheets = [shares];

  function blank() {
    return {
      workflow: null,
      source: '',
      address: null,
      nav: null,
      elk: null,
      drawing: null,
      drawingKey: '',
      analyses: new Map(),
      shownKey: null,
      markedKey: null,
      marked: [],
      rows: [],
      shut: [false, false, false],
      widths: PANE_SHARES.slice(),
    };
  }

  function el(tag, attrs, children) {
    const node = document.createElement(tag);
    for (const key of Object.keys(attrs || {})) node.setAttribute(key, String(attrs[key]));
    for (const child of children || []) node.appendChild(typeof child === 'string' ? document.createTextNode(child) : child);
    return node;
  }

  const text = (tag, attrs, value) => {
    const node = el(tag, attrs);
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

  const typeOf = (name) => view.workflow.types.find((t) => t.name === name);

  function analysisOf(type) {
    if (!view.analyses.has(type.name)) view.analyses.set(type.name, AwGraph.analyze(type));
    return view.analyses.get(type.name);
  }

  // ---- terms: a label that equals a glossary term shows its meaning on hover and on keyboard focus, as plain text

  function tipOn(meaning) {
    const tip = $('tip');
    tip.textContent = meaning;
    show(tip, true);
  }

  const tipOff = () => show($('tip'), false);

  function term(node, label) {
    const meaning = view.workflow ? AwDetail.termOf(view.workflow, label) : undefined;
    if (meaning === undefined) return node;
    node.classList.add('term');
    node.setAttribute('tabindex', '0');
    node.setAttribute('aria-describedby', 'tip');
    node.addEventListener('mouseenter', () => tipOn(meaning));
    node.addEventListener('mouseleave', tipOff);
    node.addEventListener('focus', () => tipOn(meaning));
    node.addEventListener('blur', tipOff);
    return node;
  }

  const labelled = (tag, label, attrs) => term(text(tag, attrs || {}, label), label);

  // ---- reset: everything shown for a workflow goes at once; a failed load leaves nothing of the previous one

  function clear() {
    Object.assign(view, blank());
    show($('view'), false);
    show($('empty'), false);
    for (const id of ['tabs', 'family', 'overview', 'guide', 'source', 'legend', 'title', 'subtitle', 'source-name', 'wf-id', 'wf-roles']) $(id).textContent = '';
    show($('family'), false);
    show($('overview'), false);
    say('type-description', '');
    AwMap.clear(svg);
    $('back').disabled = true;
    markFocus(false);
    tipOff();
    applyShares();
    paneButtons();
    say('notice', '');
  }

  function showError(source, problem) {
    clear();
    show($('load-controls'), true);
    say('error', 'Could not load ' + source + ': ' + problem);
  }

  function syncAddress() {
    const nav = view.nav;
    const search = AwLoad.writeQuery(location.search, {
      url: view.address === null ? undefined : view.address,
      type: nav && nav.type !== null ? nav.type : undefined,
      state: nav && nav.state !== null ? nav.state : undefined,
    });
    history.replaceState(null, '', location.pathname + search);
  }

  function syncShare() {
    const picked = view.workflow !== null && view.address === null;
    $('copy').disabled = view.workflow === null || picked;
    say('share', picked ? SHARE_TEXT : '');
  }

  // ---- downloads

  function save(blob, name) {
    const link = el('a', { download: name });
    const url = URL.createObjectURL(blob);
    link.href = url;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  function saveImage() {
    if (view.drawing === null) return;
    AwMap.picture(view.drawing, view.nav.hidden, view.workflow.sourceFile)
      .then((blob) => save(blob, AwDetail.imageName(view.workflow.sourceFile)))
      .catch((error) => say('notice', 'Could not save the image: ' + error.message));
  }

  function saveSource() {
    if (view.workflow === null) return;
    const file = AwDetail.sourceDownload(view.workflow.sourceFile, view.workflow.source);
    save(new Blob([file.text], { type: 'text/plain;charset=utf-8' }), file.name);
  }

  // ---- view state

  function selection(nav) {
    const sel = { roles: nav.roles.slice() };
    if (nav.type !== null) sel.type = nav.type;
    if (nav.state !== null) sel.state = nav.state;
    if (nav.move !== null) sel.move = nav.move;
    if (nav.part !== null) sel.part = nav.part;
    return sel;
  }

  // Applies a new view state and repaints; the saved focus view comes back through `restore` once.
  function setNav(next, options) {
    const restore = next.restore;
    view.nav = restore ? Object.assign({}, next, { restore: null }) : next;
    AwMap.clearLine(mapPane);
    syncAddress();
    return paint(Object.assign({ restore }, options)).catch(drawFailed);
  }

  const union = (list, item) => (list.includes(item) ? list.slice() : [...list, item]);

  // A state picked on the map: starts a new trail, keeps every open region open.
  function selectedAt(nav, type, state) {
    const base = nav.type === type ? nav : Object.assign(AwNav.selectType(nav, type), { expanded: union(nav.expanded, type) });
    const picked = base.state === state ? base : AwNav.follow(base, state);
    return Object.assign({}, picked, { back: [], move: null, dimming: true, expanded: union(picked.expanded, type), restore: null });
  }

  function toggleFocus() {
    const nav = view.nav;
    if (nav === null || (nav.state === null && nav.focus === null)) return;
    setNav(AwNav.focus(nav, AwMap.currentView(mapPane)));
  }

  const nextForward = () => (view.nav.type !== null && view.nav.state !== null ? AwGraph.nextForward(view.workflow, view.nav.type, view.nav.state) : undefined);

  const mapHandlers = {
    state(type, state) {
      const nav = view.nav;
      if (nav.type === type && nav.state === state && nav.move === null && nav.dimming) return;
      setNav(selectedAt(nav, type, state));
    },
    focus(type, state) {
      const nav = selectedAt(view.nav, type, state);
      setNav(AwNav.focus(nav, AwMap.currentView(mapPane)));
    },
    region(type) {
      const nav = view.nav;
      if (nav.expanded.includes(type)) {
        setNav(Object.assign({}, nav, { expanded: nav.expanded.filter((t) => t !== type), restore: null }));
        return;
      }
      const opened = Object.assign(AwNav.selectType(nav, type), { expanded: union(nav.expanded, type) });
      setNav(opened);
    },
    background() {
      const nav = view.nav;
      if (!nav.dimming) return;
      setNav(Object.assign({}, nav, { dimming: false, restore: null }));
    },
  };

  const legendHandlers = {
    kind: (kind) => setNav(AwNav.toggleKind(view.nav, kind)),
    role: (role) => {
      const nav = view.nav;
      setNav(nav.roles.includes(role) ? Object.assign({}, nav, { roles: nav.roles.filter((r) => r !== role), restore: null }) : AwNav.pickRole(nav, role));
    },
    showAll: () => setNav(AwNav.showAllRoles(view.nav)),
  };

  // ---- painting

  const layoutKey = (nav) => nav.expanded.slice().sort().join('\u0000') + '|' + nav.hidden.slice().sort().join('\u0000');

  function drawFailed(error) {
    showError(view.source || 'the export', 'could not draw the map: ' + (error && error.message ? error.message : String(error)));
  }

  async function paint(options) {
    const workflow = view.workflow;
    if (workflow === null) return;
    const token = ++drawToken;
    const key = layoutKey(view.nav);
    if (view.drawing === null || view.drawingKey !== key) {
      const drawing = await AwGraph.layout(workflow, new Set(view.nav.expanded), new Set(view.nav.hidden), view.elk);
      if (workflow !== view.workflow || token !== drawToken) return;
      view.drawing = drawing;
      view.drawingKey = key;
    }
    const nav = view.nav;
    AwMap.render(svg, workflow, nav, view.drawing, mapHandlers);
    AwMap.legend($('legend'), workflow, nav, legendHandlers);
    drawTabs();
    drawOverview();
    drawGuide();
    markSource();
    markFocus(nav.focus !== null);
    $('back').disabled = nav.back.length === 0;
    if (options && options.restore) AwMap.restoreView(mapPane, options.restore);
    else if (nav.focus !== null) AwMap.zoomTo(mapPane, AwGraph.focusBox(view.drawing, AwGraph.lit(workflow, selection(nav)).states));
    else if (options && options.reveal) reveal();
  }

  function markFocus(on) {
    $('focus').classList.toggle('on', on);
    $('focus').setAttribute('aria-pressed', on ? 'true' : 'false');
  }

  // Scrolls the selected state into view when it is off the visible part of the map.
  function reveal() {
    const box = svg.querySelector('.node.selected .box');
    if (!box) return;
    const at = box.getBoundingClientRect();
    const pane = mapPane.getBoundingClientRect();
    const shift = (low, high, from, to, rest) => (low < from ? low - from - rest : high > to ? high - to + rest : 0);
    const left = shift(at.left, at.right, pane.left, pane.right, pane.width / 4);
    const top = shift(at.top, at.bottom, pane.top, pane.bottom, pane.height / 4);
    if (left !== 0 || top !== 0) AwMotion.glide(mapPane, { left: mapPane.scrollLeft + left, top: mapPane.scrollTop + top });
  }

  // ---- tabs and the overview line

  function tab(name, selected, faint, onClick) {
    const node = text('button', { type: 'button', class: 'tab' + (selected ? ' selected' : '') + (faint ? ' parent' : ''), 'aria-pressed': selected ? 'true' : 'false' }, name);
    node.addEventListener('click', onClick);
    return node;
  }

  function drawTabs() {
    const nav = view.nav;
    const families = AwDetail.families(view.workflow);
    let group = null;
    if (nav.type !== null) {
      group = families.first.includes(nav.type) ? nav.type : families.first.find((root) => (families.under[root] || []).includes(nav.type));
      group = group === undefined ? null : group;
    }
    const choose = (name) => () => setNav(AwNav.selectType(view.nav, name), { reveal: true });
    const first = $('tabs');
    const second = $('family');
    const kept = [AwMotion.carry(first, '.tab', tabKey, tabFlags), AwMotion.carry(second, '.tab', tabKey, tabFlags)];
    first.textContent = '';
    first.appendChild(tab('All types', nav.type === null, false, choose(null)));
    for (const name of families.first) first.appendChild(tab(name, name === group, name === group && nav.type !== name, choose(name)));
    second.textContent = '';
    const children = group === null ? [] : families.under[group] || [];
    for (const name of children) second.appendChild(tab(name, name === nav.type, false, choose(name)));
    show(second, children.length > 0);
    AwMotion.mark(first, kept[0], '.tab', tabKey, tabFlags);
    AwMotion.mark(second, kept[1], '.tab', tabKey, tabFlags);
  }

  const tabKey = (node) => node.textContent;
  const tabFlags = (node) => (node.classList.contains('selected') ? ['selected'] : []);
  const cardKey = (node) => node.getAttribute('data-move');
  const cardFlags = (node) => ['sel', 'dim'].filter((flag) => node.classList.contains(flag));

  function drawOverview() {
    const nav = view.nav;
    const box = $('overview');
    box.textContent = '';
    show(box, nav.type !== null);
    if (nav.type === null) {
      say('type-description', '');
      return;
    }
    for (const piece of AwDetail.overview(view.workflow, nav.type)) {
      const node = text('span', {}, piece.text);
      box.appendChild(piece.term ? term(node, piece.term) : node);
    }
    say('type-description', typeOf(nav.type).description || '');
  }

  // ---- details pane

  function roleName(role) {
    const look = AwGraph.roleStyle(view.workflow, role);
    return term(text('span', { class: 'actor role-c' + look.index }, look.shape + ' ' + role), role);
  }

  function roleList(roles) {
    const box = el('span', { class: 'by' });
    roles.forEach((role, i) => {
      if (i > 0) box.appendChild(document.createTextNode(', '));
      box.appendChild(roleName(role));
    });
    return box;
  }

  function partHint(part) {
    const declared = view.workflow.parts.find((p) => p.name === part);
    return declared ? [declared.title, declared.description].filter(Boolean).join(' - ') : '';
  }

  function chip(label, part, optional) {
    const base = 'chip' + (optional ? ' opt' : '');
    if (!part) return text('span', { class: base + ' plain' }, label);
    const picked = view.nav.part === part;
    const hint = (optional ? 'Optional. ' : '') + 'Show every state that uses this.' + (partHint(part) ? ' ' + partHint(part) : '');
    const node = text('button', { type: 'button', class: base + (picked ? ' sel' : ''), 'aria-pressed': picked ? 'true' : 'false', title: hint }, label);
    node.addEventListener('click', () => setNav(AwNav.pickPart(view.nav, part)));
    return node;
  }

  function fact(label, items) {
    const row = el('div', { class: 'field' });
    const values = el('span');
    items.forEach((item, i) => {
      if (i > 0) values.appendChild(document.createTextNode(', '));
      values.appendChild(item);
    });
    row.append(labelled('b', label), values);
    return row;
  }

  function linkButton(label, onClick) {
    const node = text('button', { type: 'button', class: 'link' }, label);
    node.addEventListener('click', onClick);
    return node;
  }

  const follow = (state) => setNav(AwNav.follow(view.nav, state), { reveal: true });

  function guardRows(move) {
    const when = [];
    const rest = [];
    for (const call of (move.calls && move.calls.guards) || []) {
      const inputs = call.inputs || {};
      if (call.name === 'compare' && typeof inputs.left === 'string' && inputs.left.indexOf('$output.') === 0) {
        when.push(inputs.left.slice('$output.'.length) + ' ' + (inputs.op === undefined ? '==' : inputs.op) + ' ' + String(inputs.right));
      } else rest.push(call.name);
    }
    return { when, rest };
  }

  function listCell(values) {
    const cell = el('dd');
    for (const value of values) cell.appendChild(text('div', {}, value));
    return cell;
  }

  function addRow(list, label, values) {
    if (values.length === 0) return;
    list.append(labelled('dt', label), listCell(values));
  }

  function spanButtons(workflow, nav, state, move) {
    const found = AwDetail.spans(workflow.source, nav.type, state.name, move.trigger);
    return found.map((span) => {
      const label = span.to - span.from > 1 ? 'Lines ' + (span.from + 1) + '-' + span.to : 'Line ' + (span.from + 1);
      return linkButton(label, () => scrollSource(span.from));
    });
  }

  function moveBody(card, state, move, detail) {
    const body = el('div', { class: 'body' });
    if (move.description) body.appendChild(text('p', {}, move.description));
    const sent = detail.fields.slice().sort((a, b) => Number(b.required) - Number(a.required));
    if (sent.length > 0) {
      body.appendChild(fact('Output', sent.map((f) => {
        const bound = move.bindings.find((b) => b.property === f.name);
        return chip(f.name, bound ? bound.part : null, !f.required);
      })));
    }
    if (detail.writes.length > 0) body.appendChild(fact('Writes', detail.writes.map((w) => chip(w.part, w.part, false))));
    if (move.files.length > 0) body.appendChild(fact('Creates', move.files.map((name) => linkButton(name, () => setNav(AwNav.selectType(view.nav, name), { reveal: true })))));
    const reads = [...new Set(move.reads.flatMap((r) => r.parts))];
    const parentReads = [...new Set(move.reads.flatMap((r) => r.parentParts))];
    if (reads.length > 0) body.appendChild(fact('Reads', reads.map((p) => chip(p, p, false))));
    if (parentReads.length > 0) body.appendChild(fact('Parent reads', parentReads.map((p) => chip(p, p, false))));
    const defined = spanButtons(view.workflow, view.nav, state, move);
    if (defined.length > 0) body.appendChild(fact('Defined in', defined));
    card.appendChild(body);
  }

  function moveCard(type, state, index, kind, detail) {
    const move = state.moves[index];
    const nav = view.nav;
    const chosen = nav.move === index;
    const dim = nav.roles.length > 0 && !move.roles.some((r) => nav.roles.includes(r));
    const card = el('div', { class: 'mv ' + KIND_CLASS[kind] + (chosen ? ' sel' : '') + (dim ? ' dim' : ''), 'data-move': String(index) });
    const leaves = move.to !== undefined && move.to !== state.name && type.states.some((s) => s.name === move.to);
    const target = move.to !== undefined ? (move.to === state.name ? 'stays in ' + move.to : '\u2192 ' + move.to) : move.returns ? '\u21A9 returns to where it paused' : 'stays here';
    const head = el('div', { class: 'move-head' });
    const pick = el('button', { type: 'button', class: 'move-pick', 'aria-expanded': chosen ? 'true' : 'false' }, [
      text('b', { class: 'trigger' }, move.trigger),
      text('span', { class: 'dest' }, target),
    ]);
    pick.addEventListener('click', () => setNav(AwNav.pickMove(view.nav, chosen ? null : index)));
    head.appendChild(pick);
    if (KIND_LABEL[kind]) head.appendChild(labelled('span', KIND_LABEL[kind], { class: 'kind' }));
    if (leaves) {
      const go = text('button', { type: 'button', class: 'btn small go', title: 'Show the ' + move.to + ' state' }, 'View \u2192');
      go.addEventListener('click', () => follow(move.to));
      head.appendChild(go);
    }
    card.appendChild(head);
    card.appendChild(roleList(move.roles));
    const rows = el('dl');
    const guards = guardRows(move);
    if (move.on) addRow(rows, 'On', [move.on]);
    addRow(rows, 'When', guards.when);
    addRow(rows, 'If', guards.rest);
    addRow(rows, 'Before', move.steps.before);
    addRow(rows, 'Do', move.steps.do);
    addRow(rows, 'After', move.steps.after);
    if (move.lease) addRow(rows, 'Lease', [move.lease]);
    if (rows.children.length > 0) card.appendChild(rows);
    if (chosen) moveBody(card, state, move, detail);
    return card;
  }

  function section(title, note, cards, any) {
    const head = labelled('h4', title, any ? { class: 'any' } : {});
    if (note) head.appendChild(text('small', {}, note));
    return [head, ...cards];
  }

  function guideOverview(guide) {
    $('title').textContent = 'All types';
    $('subtitle').textContent = 'Open a region on the map, or pick a type.';
    const list = el('div', { class: 'intro' });
    for (const type of view.workflow.types) {
      const row = el('div', { class: 'mv k-stay' });
      const pick = text('button', { type: 'button', class: 'move-pick' }, type.name);
      pick.addEventListener('click', () => setNav(AwNav.selectType(view.nav, type.name), { reveal: true }));
      row.appendChild(el('div', { class: 'move-head' }, [pick]));
      if (type.description) row.appendChild(text('p', { class: 'muted' }, type.description));
      list.appendChild(row);
    }
    guide.appendChild(list);
  }

  function comesFrom(type, state, analysis) {
    const from = [];
    for (const other of type.states) {
      if (other.name === state.name || from.includes(other.name)) continue;
      const kinds = analysis.kinds.get(other.name);
      if (other.moves.some((m, i) => m.to === state.name && kinds[i] !== 'universal')) from.push(other.name);
    }
    return from;
  }

  function drawGuide() {
    const nav = view.nav;
    const guide = $('guide');
    const key = nav.type === null ? '' : nav.type + '/' + nav.state;
    const same = view.shownKey === key;
    const keep = same ? guide.scrollTop : 0;
    const shown = view.shownKey;
    const kept = same ? AwMotion.carry(guide, '.mv[data-move]', cardKey, cardFlags) : null;
    view.shownKey = key;
    if (!same && shown) restartEnter(guide);
    guide.textContent = '';
    if (nav.type === null || nav.state === null) {
      guideOverview(guide);
      return;
    }
    const type = typeOf(nav.type);
    const state = type.states.find((s) => s.name === nav.state);
    const detail = AwExport.stateDetail(view.workflow, nav.type, nav.state);
    const analysis = analysisOf(type);
    $('title').textContent = state.name;
    const subtitle = $('subtitle');
    subtitle.textContent = '';
    subtitle.append(labelled('span', 'Type'), document.createTextNode(' ' + type.name));
    if (type.initial === state.name) subtitle.append(document.createTextNode(' \u00B7 '), labelled('span', 'Initial'));
    if (state.terminal) subtitle.append(document.createTextNode(' \u00B7 '), labelled('span', 'Terminal'));
    const intro = el('div', { class: 'intro' });
    if (nav.part !== null) intro.appendChild(text('p', { class: 'muted' }, 'Bright states use “' + nav.part + '”. Esc clears.'));
    if (detail.description) intro.appendChild(text('p', {}, detail.description));
    const chips = AwDetail.chips(view.workflow, nav.type, nav.state);
    if (chips.reads.length > 0) intro.appendChild(fact('Reads', chips.reads.map((c) => chip(c.part, c.part, c.optional))));
    if (chips.parentReads.length > 0) intro.appendChild(fact('Parent reads', chips.parentReads.map((c) => chip(c.part, c.part, c.optional))));
    if (chips.writes.length > 0) intro.appendChild(fact('Writes', chips.writes.map((c) => chip(c.part, c.part, c.optional))));
    const from = comesFrom(type, state, analysis);
    if (from.length > 0) intro.appendChild(fact('Comes from', from.map((name) => linkButton(name, () => follow(name)))));
    guide.appendChild(intro);
    const kinds = analysis.kinds.get(state.name);
    const own = [];
    const everywhere = [];
    state.moves.forEach((m, i) => (kinds[i] === 'universal' ? everywhere : own).push(moveCard(type, state, i, kinds[i], detail.moves[i])));
    if (own.length > 0) guide.append(...section('Moves', '', own, false));
    if (everywhere.length > 0) guide.append(...section('From any open state', '', everywhere, true));
    if (state.moves.length === 0) intro.appendChild(text('p', { class: 'muted' }, 'No moves out of this state.'));
    guide.scrollTop = keep;
    if (kept !== null) AwMotion.mark(guide, kept, '.mv[data-move]', cardKey, cardFlags);
  }

  // The detail content fades in on a real state change; a second change while it plays starts it over.
  function restartEnter(guide) {
    guide.classList.remove('enter');
    void guide.offsetWidth;
    guide.classList.add('enter');
  }

  // ---- source pane

  function drawSource() {
    const box = $('source');
    box.textContent = '';
    view.rows = [];
    const lines = view.workflow.source.split('\n').map((line) => line.replace(/\r$/, ''));
    const shown = Math.min(lines.length, SOURCE_ROWS_MAX);
    const frag = document.createDocumentFragment();
    for (let i = 0; i < shown; i++) {
      const row = el('div', { class: 'line' }, [text('span', { class: 'no' }, String(i + 1)), text('span', { class: 'src' }, lines[i])]);
      view.rows.push(row);
      frag.appendChild(row);
    }
    if (lines.length > shown) frag.appendChild(text('div', { class: 'line more' }, 'Showing the first ' + shown + ' of ' + lines.length + ' lines. Download the source for the rest.'));
    box.appendChild(frag);
    $('source-name').textContent = view.workflow.sourceFile;
  }

  function scrollSource(line) {
    const row = view.rows[line];
    if (row) AwMotion.glide($('source'), { top: row.offsetTop - 40 });
  }

  // The lines of the selected move, or of every move of the selected state that only this state offers.
  function markSource() {
    const nav = view.nav;
    const key = nav.type + '/' + nav.state + '/' + nav.move;
    for (const row of view.marked) row.classList.remove('hl', 'starts', 'ends');
    view.marked = [];
    if (nav.type === null || nav.state === null) {
      view.markedKey = key;
      return;
    }
    const type = typeOf(nav.type);
    const state = type.states.find((s) => s.name === nav.state);
    const kinds = analysisOf(type).kinds.get(state.name);
    const moves = nav.move === null ? state.moves.filter((m, i) => kinds[i] !== 'universal') : [state.moves[nav.move]];
    let first = -1;
    for (const move of moves) {
      for (const span of AwDetail.spans(view.workflow.source, nav.type, nav.state, move.trigger)) {
        for (let i = span.from; i < span.to && i < view.rows.length; i++) {
          view.rows[i].classList.add('hl');
          view.marked.push(view.rows[i]);
        }
        if (span.from < view.rows.length) {
          view.rows[span.from].classList.add('starts');
          if (first < 0 || span.from < first) first = span.from;
        }
        if (span.to - 1 < view.rows.length) view.rows[span.to - 1].classList.add('ends');
      }
    }
    if (first >= 0 && view.markedKey !== key) scrollSource(first);
    view.markedKey = key;
  }

  // ---- panes: drag a divider to resize, fold a pane to a strip

  function applyShares() {
    shares.replaceSync(view.widths.map((w, i) => '.pane-' + i + ' { flex-grow: ' + w + '; }').join('\n'));
  }

  function paneButtons() {
    const open = view.shut.map((s) => !s);
    PANE_IDS.forEach((id, i) => {
      $('pane-' + id).classList.toggle('shut', view.shut[i]);
      $('fold-' + id).disabled = !AwNav.canCollapse(open, i);
      $('rail-' + id).setAttribute('aria-expanded', view.shut[i] ? 'false' : 'true');
    });
  }

  function shutPane(index, on) {
    const open = view.shut.map((s) => !s);
    if (on && !AwNav.canCollapse(open, index)) return;
    view.shut[index] = on;
    paneButtons();
  }

  function bindSplitter(bar, index) {
    bar.addEventListener('pointerdown', (event) => {
      const open = PANE_IDS.map((id, i) => i).filter((i) => !view.shut[i]);
      const left = open.filter((i) => i <= index).pop();
      const right = open.find((i) => i > index);
      if (left === undefined || right === undefined) return;
      for (const i of open) view.widths[i] = $('pane-' + PANE_IDS[i]).getBoundingClientRect().width;
      applyShares();
      const origin = event.clientX;
      const widths = [view.widths[left], view.widths[right]];
      bar.setPointerCapture(event.pointerId);
      bar.classList.add('on');
      const move = (m) => {
        const [a, b] = AwNav.split(widths[0], widths[1], m.clientX - origin);
        view.widths[left] = a;
        view.widths[right] = b;
        applyShares();
      };
      const stop = () => {
        bar.classList.remove('on');
        bar.removeEventListener('pointermove', move);
        bar.removeEventListener('lostpointercapture', stop);
      };
      bar.addEventListener('pointermove', move);
      bar.addEventListener('lostpointercapture', stop);
      event.preventDefault();
    });
  }

  PANE_IDS.forEach((id, i) => {
    $('fold-' + id).addEventListener('click', () => shutPane(i, true));
    $('rail-' + id).addEventListener('click', () => shutPane(i, false));
  });
  bindSplitter($('split-0'), 0);
  bindSplitter($('split-1'), 1);
  paneButtons();
  applyShares();

  // ---- loading

  function showWorkflow(workflow, address, wanted, source) {
    clear();
    const chosen = wanted.type || wanted.state ? AwExport.choose(workflow, wanted.type, wanted.state) : null;
    view.workflow = workflow;
    view.source = source;
    view.address = address;
    view.elk = new ELK();
    view.nav = AwNav.initial(workflow, chosen === null ? null : { type: chosen.type, state: chosen.state });
    $('wf-id').textContent = workflow.id;
    $('wf-roles').textContent = 'roles: ' + workflow.roles.join(', ');
    say('error', '');
    say('notice', chosen === null ? '' : chosen.notice);
    show($('view'), true);
    drawSource();
    syncShare();
    syncAddress();
    paint({ reveal: true }).catch(drawFailed);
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
    showWorkflow(parsed.workflow, address, wanted, loaded.source);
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

  // ---- toolbar and keys

  $('expand').addEventListener('click', () => view.nav && setNav(AwNav.expandAll(view.nav, view.workflow.types.map((t) => t.name))));
  $('collapse').addEventListener('click', () => view.nav && setNav(AwNav.collapseAll(view.nav)));
  $('zoom-in').addEventListener('click', () => AwMap.zoomBy(mapPane, 1));
  $('zoom-out').addEventListener('click', () => AwMap.zoomBy(mapPane, -1));
  $('fit').addEventListener('click', () => AwMap.fit(mapPane));
  $('focus').addEventListener('click', toggleFocus);
  $('image').addEventListener('click', saveImage);
  $('source-download').addEventListener('click', saveSource);
  $('back').addEventListener('click', () => view.nav && setNav(AwNav.back(view.nav), { reveal: true }));

  const TEXT_INPUTS = ['checkbox', 'radio', 'button', 'file', 'submit', 'reset'];

  function inTextField(target) {
    if (!target || !target.tagName) return false;
    if (target.tagName === 'TEXTAREA' || target.tagName === 'SELECT' || target.isContentEditable) return true;
    return target.tagName === 'INPUT' && !TEXT_INPUTS.includes(target.type);
  }

  document.addEventListener('keydown', (event) => {
    if (view.nav === null || event.altKey || event.ctrlKey || event.metaKey) return;
    const next = AwNav.key(view.nav, event.key, inTextField(event.target), nextForward);
    if (next === null) return;
    event.preventDefault();
    setNav(next, { reveal: event.key !== 'Escape' });
  });

  document.addEventListener('dragover', (event) => {
    event.preventDefault();
    if (!$('load-controls').hidden) document.body.classList.add('drop-target');
  });
  document.addEventListener('dragleave', (event) => {
    if (event.relatedTarget === null) document.body.classList.remove('drop-target');
  });
  document.addEventListener('drop', (event) => {
    event.preventDefault();
    document.body.classList.remove('drop-target');
    if ($('load-controls').hidden) return;
    const file = event.dataTransfer && event.dataTransfer.files && event.dataTransfer.files[0];
    if (file) loadFile(file);
  });

  syncShare();
  const query = AwLoad.readQuery(location.search);
  if (query.url) loadAddress(query.url, query);
  else {
    show($('load-controls'), true);
    show($('empty'), true);
  }
})();
