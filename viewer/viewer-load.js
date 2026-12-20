// Gets a workflow export's text from a web address or a picked file, and reads and writes the viewer's own query (?url=&type=&state=).
// No DOM: the base address, fetch and file arrive as arguments. Classic script: file:// blocks ES modules, so it publishes one global.
(function () {
  'use strict';

  const MAX_BYTES = 5 * 1024 * 1024;
  const KEYS = ['url', 'type', 'state'];

  const SCHEME_PROBLEM = 'only http and https addresses can be loaded.';
  const FETCH_PROBLEM = 'the address could not be fetched (offline, or the site does not allow cross-origin reads).';
  const SIZE_PROBLEM = 'larger than 5 MB.';
  const READ_PROBLEM = 'the content could not be read.';

  const fail = (source, problem) => ({ ok: false, error: { source, problem } });
  const done = (text, source) => ({ ok: true, text, source });

  // Resolved address when it is http or https, else null (also for text the URL parser refuses).
  function resolveWeb(address, baseHref) {
    try {
      const url = new URL(address, baseHref);
      return url.protocol === 'http:' || url.protocol === 'https:' ? url.href : null;
    } catch (e) {
      return null;
    }
  }

  // Content-Length counts bytes; anything that is not a plain integer is ignored.
  function declaredBytes(response) {
    const raw = response.headers.get('content-length');
    return typeof raw === 'string' && /^\s*\d+\s*$/.test(raw) ? Number(raw) : null;
  }

  function statusProblem(response) {
    const text = response.statusText ? ' ' + response.statusText : '';
    return 'the server answered ' + response.status + text + '.';
  }

  // Cancels without throwing: a failed cancel must not change the outcome.
  function cancelQuietly(target) {
    try {
      return Promise.resolve(target.cancel()).then(() => undefined, () => undefined);
    } catch (e) {
      return Promise.resolve();
    }
  }

  function joined(parts, total) {
    const bytes = new Uint8Array(total);
    let at = 0;
    for (const part of parts) {
      bytes.set(part, at);
      at += part.byteLength;
    }
    return bytes;
  }

  // Reads chunks until the stream ends; the first chunk that takes the count past maxBytes cancels the reader and yields null.
  function readCapped(reader, maxBytes) {
    const parts = [];
    let total = 0;
    const step = () => reader.read().then((chunk) => {
      if (chunk.done) return joined(parts, total);
      total += chunk.value.byteLength;
      if (total > maxBytes) return cancelQuietly(reader).then(() => null);
      parts.push(chunk.value);
      return step();
    });
    return step();
  }

  // Content-Length counts bytes, and so does the stream: over the cap the body is cancelled, not read to the end.
  function readBody(response, source, maxBytes) {
    const declared = declaredBytes(response);
    if (declared !== null && declared > maxBytes) {
      const cancelled = response.body ? cancelQuietly(response.body) : Promise.resolve();
      return cancelled.then(() => fail(source, SIZE_PROBLEM));
    }
    if (!response.body) return Promise.resolve(done('', source));
    return Promise.resolve().then(() => readCapped(response.body.getReader(), maxBytes)).then(
      (bytes) => (bytes === null ? fail(source, SIZE_PROBLEM) : done(new TextDecoder('utf-8').decode(bytes), source)),
      () => fail(source, READ_PROBLEM));
  }

  function fetchText(address, baseHref, fetchImpl, maxBytes = MAX_BYTES) {
    const href = resolveWeb(address, baseHref);
    if (href === null) return Promise.resolve(fail(address, SCHEME_PROBLEM));
    let pending;
    try {
      pending = Promise.resolve(fetchImpl(href, { credentials: 'omit', referrerPolicy: 'no-referrer', redirect: 'follow' }));
    } catch (e) {
      pending = Promise.reject(e);
    }
    return pending.then(
      (response) => {
        const ok = response.status >= 200 && response.status <= 299;
        return ok ? readBody(response, address, maxBytes) : fail(address, statusProblem(response));
      },
      () => fail(address, FETCH_PROBLEM));
  }

  // File.size counts bytes; over the cap the file is never read.
  function readFile(file, maxBytes = MAX_BYTES) {
    const source = file.name;
    if (file.size > maxBytes) return Promise.resolve(fail(source, SIZE_PROBLEM));
    return file.text().then(
      (text) => done(text, source),
      () => fail(source, READ_PROBLEM));
  }

  // '+' reads as a space; a bad escape drops the pair.
  function decode(raw) {
    try {
      return decodeURIComponent(raw.replace(/\+/g, ' '));
    } catch (e) {
      return null;
    }
  }

  function pairsOf(search) {
    const body = search.charAt(0) === '?' ? search.slice(1) : search;
    return body === '' ? [] : body.split('&');
  }

  function keyOf(pair) {
    const cut = pair.indexOf('=');
    return cut < 0 ? pair : pair.slice(0, cut);
  }

  // The first non-empty value of each known key wins.
  function readQuery(search) {
    const result = {};
    for (const pair of pairsOf(search)) {
      const cut = pair.indexOf('=');
      const key = cut < 0 ? pair : pair.slice(0, cut);
      if (!KEYS.includes(key) || Object.prototype.hasOwnProperty.call(result, key)) continue;
      const value = cut < 0 ? '' : decode(pair.slice(cut + 1));
      if (value) result[key] = value;
    }
    return result;
  }

  // Unknown keys keep their text and order; known keys are rewritten from values, after them, in url, type, state order.
  function writeQuery(search, values) {
    const kept = pairsOf(search).filter((pair) => pair !== '' && !KEYS.includes(keyOf(pair)));
    const written = KEYS
      .filter((key) => typeof values[key] === 'string' && values[key] !== '')
      .map((key) => key + '=' + encodeURIComponent(values[key]));
    const all = kept.concat(written);
    return all.length === 0 ? '' : '?' + all.join('&');
  }

  globalThis.AwLoad = { fetchText, readFile, readQuery, writeQuery };
})();
