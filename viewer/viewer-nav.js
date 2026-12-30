// View state of the viewer: selection, back path, focus, Esc layers, picked roles and part, hidden line kinds, expanded types, key routing, pane limits.
// No DOM, no network. Every function returns a new state and leaves its input alone. Classic script: file:// blocks ES modules, so it publishes one global.
(function () {
  'use strict';

  const MIN_PANE = 180;

  const copyView = (view) => (view ? { zoom: view.zoom, left: view.left, top: view.top } : null);

  // A fresh copy of `s` with `changes` applied. `restore` is only set by the move that leaves focus, so it never goes stale.
  function next(s, changes) {
    const result = {
      type: s.type,
      state: s.state,
      move: s.move,
      back: s.back.slice(),
      focus: copyView(s.focus),
      restore: null,
      roles: s.roles.slice(),
      part: s.part,
      hidden: s.hidden.slice(),
      expanded: s.expanded.slice(),
      dimming: s.dimming,
      initials: Object.assign({}, s.initials),
      overviewType: s.overviewType,
    };
    return Object.assign(result, changes);
  }

  const addOnce = (list, item) => (list.includes(item) ? list.slice() : [...list, item]);
  const toggled = (list, item) => (list.includes(item) ? list.filter((x) => x !== item) : [...list, item]);

  // `chosen`: optional {type, state}. The state keeps the initial state of every type so selectType needs no workflow.
  function initial(workflow, chosen) {
    const initials = {};
    for (const t of workflow.types) initials[t.name] = t.initial;
    const type = chosen && chosen.type !== undefined ? chosen.type : null;
    const state = chosen && chosen.state !== undefined && type !== null ? chosen.state : null;
    return {
      type,
      state,
      move: null,
      back: [],
      focus: null,
      restore: null,
      roles: [],
      part: null,
      hidden: [],
      expanded: type === null ? [] : [type],
      dimming: false,
      initials,
      overviewType: null,
    };
  }

  // null = All types: nothing selected.
  function selectType(s, typeName) {
    if (typeName === null || typeName === undefined) {
      return next(s, { type: null, state: null, move: null, back: [], focus: null, roles: [], part: null, dimming: false, overviewType: null });
    }
    return next(s, {
      type: typeName,
      state: s.initials[typeName] === undefined ? null : s.initials[typeName],
      move: null,
      back: [],
      focus: null,
      roles: [],
      part: null,
      dimming: false,
      expanded: [typeName],
      overviewType: null,
    });
  }

  // The type whose relations the All types details show; null shows none.
  const pickOverviewType = (s, typeName) => next(s, { overviewType: typeName });

  // Selecting a state keeps the saved focus view: the shell decides whether to restore it.
  function select(s, stateName, back) {
    return next(s, {
      state: stateName,
      move: null,
      back,
      dimming: true,
      expanded: s.type === null ? s.expanded.slice() : addOnce(s.expanded, s.type),
    });
  }

  function follow(s, stateName) {
    if (s.state === null) return next(s, {});
    return select(s, stateName, [...s.back, s.state]);
  }

  function back(s) {
    if (s.back.length === 0) return next(s, {});
    return select(s, s.back[s.back.length - 1], s.back.slice(0, -1));
  }

  // Toggles: turning focus on saves the view; turning it off clears it and hands the saved view back in `restore`.
  function focus(s, view) {
    if (s.focus === null) return next(s, { focus: copyView(view) });
    return next(s, { focus: null, restore: copyView(s.focus) });
  }

  // One layer per press: focus, then dimming and part, then the move, then the selection itself.
  function escape(s) {
    if (s.focus !== null) return next(s, { focus: null, restore: copyView(s.focus) });
    if (s.dimming || s.part !== null) return next(s, { dimming: false, part: null });
    if (s.move !== null) return next(s, { move: null });
    if (s.state === null) return selectType(s, null);
    return next(s, {});
  }

  // null: not handled. Keys typed in a text field are never handled, and nextForward is not called for them.
  function key(s, keyName, inTextField, nextForward) {
    if (inTextField) return null;
    if (keyName === 'Escape') return escape(s);
    if (keyName === 'ArrowLeft') return back(s);
    if (keyName === 'ArrowRight') {
      const target = typeof nextForward === 'function' ? nextForward() : nextForward;
      return typeof target === 'string' ? follow(s, target) : next(s, {});
    }
    return null;
  }

  function pickMove(s, move) {
    return next(s, { move, dimming: true });
  }

  function pickRole(s, role) {
    return next(s, { roles: addOnce(s.roles, role) });
  }

  function showAllRoles(s) {
    return next(s, { roles: [] });
  }

  function pickPart(s, part) {
    if (s.part === part) return next(s, { part: null });
    return next(s, { part, dimming: true });
  }

  function toggleKind(s, kind) {
    return next(s, { hidden: toggled(s.hidden, kind) });
  }

  function expandAll(s, types) {
    return next(s, { expanded: [...new Set(types)] });
  }

  function collapseAll(s) {
    return Object.assign(selectType(s, null), { expanded: [] });
  }

  // The last open pane stays open.
  function canCollapse(open, index) {
    return open[index] === true && open.filter((o) => o === true).length > 1;
  }

  // Moves the divider by dx; each side keeps at least min(180, half of the combined width). The sum is kept.
  function split(left, right, dx) {
    const total = left + right;
    const least = Math.min(MIN_PANE, total / 2);
    const width = Math.max(least, Math.min(total - least, left + dx));
    return [width, total - width];
  }

  globalThis.AwNav = {
    initial, selectType, pickOverviewType, follow, back, focus, escape, key, pickMove, pickRole, showAllRoles,
    pickPart, toggleKind, expandAll, collapseAll, canCollapse, split,
  };
})();
