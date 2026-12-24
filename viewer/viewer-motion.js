// Motion of the viewer: duration constants, the scroll glide and the before/after diff that tells rebuilt elements which fades to play.
// Classic script (file:// blocks ES modules), so it publishes one global. The DOM glue writes class names only, never inline style.
(function () {
  'use strict';

  // The CSS repeats these values; a test checks they match.
  const STATE_MS = 250;
  const OPEN_MS = 200;
  const FADE_MS = 150;

  const clamp = (value, low, high) => Math.min(high, Math.max(low, value));

  function reduced() {
    const probe = globalThis.matchMedia;
    if (typeof probe !== 'function') return false;
    const result = probe.call(globalThis, '(prefers-reduced-motion: reduce)');
    return Boolean(result && result.matches);
  }

  // Ease-out cubic from `from` to `to`; an elapsed time outside the duration clamps to an end, a zero duration lands on `to`.
  function at(from, to, elapsed, duration) {
    if (!(duration > 0)) return to;
    const t = clamp(elapsed / duration, 0, 1);
    const eased = 1 - Math.pow(1 - t, 3);
    const result = from + (to - from) * eased;
    return result;
  }

  const SCROLL = { left: 'scrollLeft', top: 'scrollTop' };
  const RUN = '__awGlide';

  // Tweens scrollLeft/scrollTop of `element` to `target` ({left?, top?}). A newer glide on the same element replaces a running one.
  // options: { reduced?, now?, frame? }. Reduced motion, a missing frame source or a zero distance write the target at once.
  function glide(element, target, options) {
    const opts = options || {};
    const jump = opts.reduced !== undefined ? opts.reduced : reduced();
    const frame = opts.frame || globalThis.requestAnimationFrame;
    const now = opts.now || (() => globalThis.performance.now());
    const run = (element[RUN] || 0) + 1;
    element[RUN] = run;
    const axes = Object.keys(SCROLL).filter((axis) => typeof target[axis] === 'number' && Number.isFinite(target[axis]));
    const from = {};
    for (const axis of axes) from[axis] = element[SCROLL[axis]];
    const land = () => {
      for (const axis of axes) element[SCROLL[axis]] = target[axis];
    };
    const moving = axes.some((axis) => from[axis] !== target[axis]);
    if (jump || typeof frame !== 'function' || !moving) {
      if (moving) land();
      return;
    }
    const start = now();
    const step = () => {
      if (element[RUN] !== run) return;
      const elapsed = now() - start;
      if (elapsed >= STATE_MS) {
        land();
        return;
      }
      for (const axis of axes) element[SCROLL[axis]] = at(from[axis], target[axis], elapsed, STATE_MS);
      frame(step);
    };
    frame(step);
  }

  // before, after: Map<key, string[]> of flags. Result: Map<key, string[]> of '<flag>-in' / '<flag>-out' for keys present in both.
  function flips(before, after) {
    const result = new Map();
    for (const [key, was] of before) {
      if (!after.has(key)) continue;
      const now = after.get(key);
      const names = [];
      for (const flag of new Set([...was, ...now])) {
        if (was.includes(flag) === now.includes(flag)) continue;
        names.push(flag + (now.includes(flag) ? '-in' : '-out'));
      }
      if (names.length > 0) result.set(key, names);
    }
    return result;
  }

  // The flags of every element matching `selector` under `root`, by key. An element with no key is skipped.
  function carry(root, selector, keyOf, flagsOf) {
    const snapshot = new Map();
    for (const node of root.querySelectorAll(selector)) {
      const key = keyOf(node);
      if (key === null || key === undefined || key === '') continue;
      snapshot.set(key, flagsOf(node));
    }
    return snapshot;
  }

  // Adds the flip classes to the rebuilt elements: `snapshot` is the carry taken before the rebuild.
  function mark(root, snapshot, selector, keyOf, flagsOf) {
    const changes = flips(snapshot, carry(root, selector, keyOf, flagsOf));
    if (changes.size === 0) return;
    for (const node of root.querySelectorAll(selector)) {
      const names = changes.get(keyOf(node));
      if (names) node.classList.add(...names);
    }
  }

  globalThis.AwMotion = { STATE_MS, OPEN_MS, FADE_MS, reduced, at, glide, flips, carry, mark };
})();
