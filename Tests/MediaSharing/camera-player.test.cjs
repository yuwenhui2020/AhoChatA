'use strict';

// No npm dependencies: node --test Tests/MediaSharing/camera-player.test.cjs
// Run the actual, unmodified HTML IIFE in a browser-shaped VM. Assertions observe
// requests, DOM, decoder calls and source buffers, without exposing script locals.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

const htmlPath = path.resolve(__dirname, '../../Assets/camera/index.html');
const html = fs.readFileSync(htmlPath, 'utf8');
const script = html.match(/<script>([\s\S]*?)<\/script>/)[1];
const settle = () => new Promise(resolve => setImmediate(resolve));
const deferred = () => {
  let resolve, reject;
  const promise = new Promise((a, b) => { resolve = a; reject = b; });
  return { promise, resolve, reject };
};

class Events {
  constructor() { this.listeners = new Map(); }
  addEventListener(name, fn, options) {
    if (!this.listeners.has(name)) this.listeners.set(name, []);
    this.listeners.get(name).push({ fn, once: options && options.once });
  }
  removeEventListener(name, fn) {
    this.listeners.set(name, (this.listeners.get(name) || []).filter(x => x.fn !== fn));
  }
  emit(name, event = {}) {
    for (const item of [...(this.listeners.get(name) || [])]) {
      if (item.once) this.removeEventListener(name, item.fn);
      item.fn(event);
    }
  }
}

class Reader {
  constructor(ignoreCancel = false) {
    this.queue = [];
    this.waiters = [];
    this.reads = 0;
    this.cancels = 0;
    this.ignoreCancel = ignoreCancel;
    this.ended = false;
  }
  read() {
    this.reads++;
    if (this.queue.length) return Promise.resolve(this.queue.shift());
    if (this.ended) return Promise.resolve({ done: true });
    return new Promise(resolve => this.waiters.push(resolve));
  }
  push(value) {
    const item = { done: false, value: new Uint8Array(value) };
    if (this.waiters.length) this.waiters.shift()(item);
    else this.queue.push(item);
  }
  end() {
    this.ended = true;
    while (this.waiters.length) this.waiters.shift()({ done: true });
  }
  cancel() {
    this.cancels++;
    if (!this.ignoreCancel) this.end();
    return Promise.resolve();
  }
}

function packet(key = true, pts = 1, marker = 1) {
  const result = Buffer.alloc(14);
  result.writeUInt32BE(5, 0);
  result[4] = key ? 1 : 0;
  result.writeUInt32BE(pts, 5);
  result.set([0, 0, 0, 1, marker], 9);
  return result;
}
function response(bytes, headers = {}, status = 200) {
  return {
    ok: status >= 200 && status < 300, status,
    headers: { get: name => headers[name] == null ? null : String(headers[name]) },
    arrayBuffer: async () => Uint8Array.from(bytes).buffer,
    body: { cancels: 0, cancel() { this.cancels++; return Promise.resolve(); } }
  };
}

function browser(config = {}) {
  const h = {
    now: 100000, lastServerFrameAt: 100000, timers: new Map(), nextTimer: 1, requests: [], readers: [],
    decoders: [], sources: [], buffers: [], draws: [], frames: [], revoked: [],
    info: { name: 'Test phone', width: 640, height: 360, fps: 30, rotation: 0,
      codec: 'avc1.42E01E', epoch: 1, sessionId: 'share-1', source: 'screen',
      hasFrame: true, current: '640x360@1000000', adaptive: true,
      ...config.info },
    sps: Buffer.from([0x67, 0x42, 0xe0, 0x1e]),
    pps: Buffer.from([0x68, 0xce, 0x3c, 0x80]),
    autoOutput: config.autoOutput !== false,
    holdAppend: config.holdAppend || 0,
    quotaFailures: config.quotaFailures || 0,
    playCalls: 0
  };
  function setTimer(fn, delay, interval) {
    const id = h.nextTimer++;
    h.timers.set(id, { fn, at: h.now + Math.max(0, Number(delay) || 0), interval });
    return id;
  }
  h.advance = async milliseconds => {
    await settle();
    const target = h.now + milliseconds;
    let ticks = 0;
    while (true) {
      let nextId, next;
      for (const [id, item] of h.timers) {
        if (item.at <= target && (!next || item.at < next.at)) { nextId = id; next = item; }
      }
      if (!next) break;
      assert.ok(++ticks < 10000, 'fake timers must not spin forever');
      h.now = next.at;
      if (next.interval) next.at += next.interval;
      else h.timers.delete(nextId);
      next.fn();
      await settle();
    }
    h.now = target;
    await settle();
  };

  class Element extends Events {
    constructor(tag = 'div', id = '') {
      super();
      this.tagName = tag;
      this.id = id;
      this.style = {};
      this.className = '';
      this.children = [];
      this.textContent = '';
      this.paused = true;
      this.currentTime = 0;
      this.clientWidth = 1000;
      this.clientHeight = 700;
      this.width = this.height = 0;
      this.classList = {
        add: word => { if (!this.className.split(' ').includes(word)) this.className += ' ' + word; },
        remove: word => { this.className = this.className.split(' ').filter(x => x !== word).join(' '); }
      };
    }
    set innerHTML(value) { this.children = []; this._innerHTML = value; }
    get innerHTML() { return this._innerHTML || ''; }
    appendChild(el) { this.children.push(el); return el; }
    click() { this.emit('click', {}); if (this.onclick) this.onclick({ preventDefault() {} }); }
    getContext() { return config.noCanvas ? null : { drawImage: (...args) => h.draws.push(args) }; }
    toDataURL() { return 'data:image/png;base64,dGVzdA=='; }
    pause() { this.paused = true; }
    play() {
      h.playCalls++;
      if (config.play) return config.play(h);
      this.paused = false;
      this.emit('playing');
      return Promise.resolve();
    }
    load() {}
    removeAttribute(name) { if (name === 'src') this._src = ''; }
    set src(value) {
      this._src = value;
      const source = h.urls.get(value);
      if (source && !config.holdOpen) source.open();
    }
    get src() { return this._src || ''; }
    get buffered() {
      const source = h.urls.get(this.src);
      const ranges = source && source.buffer ? source.buffer.ranges : [];
      return { length: ranges.length, start: i => ranges[i][0], end: i => ranges[i][1] };
    }
  }
  h.elements = new Map();
  for (const id of html.matchAll(/\bid="([^"]+)"/g)) h.elements.set(id[1], new Element('div', id[1]));
  h.el = id => h.elements.get(id);
  const document = new Events();
  document.getElementById = h.el;
  document.createElement = tag => new Element(tag);
  h.document = document;

  class SourceBuffer extends Events {
    constructor(source) {
      super(); this.source = source; this.updating = false; this.appended = []; this.ranges = [];
      this.aborted = 0; this.removed = []; h.buffers.push(this);
    }
    appendBuffer(bytes) {
      if (h.quotaFailures > 0 && bytes.byteLength < 100) {
        h.quotaFailures--;
        const error = new Error('quota'); error.name = 'QuotaExceededError'; throw error;
      }
      this.appended.push(Array.from(bytes));
      this.updating = true;
      const isSegment = bytes.byteLength < 100;
      const finish = () => {
        if (isSegment) {
          const duration = config.segmentDuration === undefined ? 1 : config.segmentDuration;
          this.ranges = [[0, (this.ranges.length ? this.ranges[0][1] : 0) + duration]];
        }
        this.updating = false; this.emit('updateend');
      };
      if (h.holdAppend > 0) { h.holdAppend--; this.finish = finish; }
      else queueMicrotask(finish);
    }
    remove(start, end) {
      this.removed.push([start, end]);
      this.updating = true;
      queueMicrotask(() => { this.updating = false; this.emit('updateend'); });
    }
    abort() { this.aborted++; }
  }
  class MediaSource extends Events {
    static isTypeSupported() { return !config.unsupportedMime; }
    constructor() { super(); this.readyState = 'closed'; h.sources.push(this); }
    open() { this.readyState = 'open'; this.emit('sourceopen'); }
    addSourceBuffer(mime) { this.mime = mime; return this.buffer = new SourceBuffer(this); }
    endOfStream() { this.readyState = 'ended'; }
  }
  class VideoDecoder {
    constructor(callbacks) {
      this.callbacks = callbacks; this.state = 'unconfigured'; this.decodeQueueSize = 0;
      this.decoded = []; this.configs = []; this.resets = 0; this.maxQueue = 0;
      h.decoders.push(this);
    }
    configure(value) {
      if (config.failConfigure) throw new Error('unsupported config');
      this.configs.push(value); this.config = value; this.state = 'configured'; this.needsKey = true;
    }
    decode(chunk) {
      if (config.failDecode) throw new Error('decode failed');
      assert.equal(this.state, 'configured');
      assert.ok(!this.needsKey || chunk.type === 'key', 'each configure/reset requires a key frame');
      this.needsKey = false;
      this.decoded.push(chunk);
      this.decodeQueueSize++;
      this.maxQueue = Math.max(this.maxQueue, this.decodeQueueSize);
      if (h.autoOutput) queueMicrotask(() => {
        if (this.state !== 'configured') return;
        this.decodeQueueSize = Math.max(0, this.decodeQueueSize - 1);
        this.output();
      });
    }
    output() {
      const frame = { displayWidth: h.info.width, displayHeight: h.info.height,
        closed: false, close() { this.closed = true; } };
      h.frames.push(frame); this.callbacks.output(frame); return frame;
    }
    error() { this.state = 'closed'; this.callbacks.error(new Error('decoder error')); }
    reset() { this.resets++; this.state = 'unconfigured'; this.decodeQueueSize = 0; }
    close() { this.state = 'closed'; }
  }
  h.urls = new Map();
  class FakeURL extends URL {
    static createObjectURL(source) { const url = 'blob:test-' + h.urls.size; h.urls.set(url, source); return url; }
    static revokeObjectURL(url) { h.revoked.push(url); }
  }
  h.makeFrames = (extra = {}) => {
    const reader = new Reader(extra.ignoreCancel || config.ignoreCancel);
    h.readers.push(reader);
    const init = { w: h.info.width, h: h.info.height, codec: h.info.codec,
      sps: h.sps.toString('base64'), pps: h.pps.toString('base64'),
      epoch: h.info.epoch, sessionId: h.info.sessionId, ...extra.init };
    const header = Buffer.from(JSON.stringify(init) + '\n');
    if (extra.header !== false) {
      if (config.fragmentInit) {
        reader.push(header.subarray(0, 2)); reader.push(header.subarray(2, 9)); reader.push(header.subarray(9));
      } else reader.push(header);
    }
    if (config.firstFrame !== false && extra.firstFrame !== false) reader.push(packet());
    const result = response([], { 'X-Epoch': h.info.epoch });
    result.body.getReader = () => reader;
    result.body.cancel = () => reader.cancel();
    result.reader = reader;
    return result;
  };
  function defaults(url) {
    // A static encoder's frame age grows with wall time. Explicit age=0 models
    // an encoder that keeps producing while the media connection may be stuck.
    if (url.endsWith('/info')) return { ok: true, status: 200,
      json: async () => ({ lastFrameAgeMs: h.now - h.lastServerFrameAt, ...h.info }) };
    if (url.endsWith('/frames')) return h.makeFrames();
    if (url.endsWith('/mse/init.mp4')) return response(new Uint8Array(128), { 'X-Epoch': h.info.epoch });
    if (url.includes('/mse/seg?')) {
      // One segment is enough to start; the next request stays pending like a live long poll.
      if (!h.sentSegment) { h.sentSegment = true; return response([1, 2, 3], { 'X-Epoch': h.info.epoch, 'X-Seg-Index': 1 }); }
      return new Promise(() => {});
    }
    if (url.endsWith('/abr?stall=1')) return response([]);
    throw new Error('Unexpected URL: ' + url);
  }
  function fetch(url, options = {}) {
    const request = { url, options, aborted: false };
    h.requests.push(request);
    const override = config.fetch && config.fetch(url, request, h);
    const result = override === undefined ? defaults(url) : override;
    return new Promise((resolve, reject) => {
      let received;
      const abort = () => {
        request.aborted = true;
        if (config.ignoreAbort) return;
        if (received && received.reader) received.reader.cancel();
        const error = new Error('aborted'); error.name = 'AbortError'; reject(error);
      };
      if (options.signal) {
        options.signal.addEventListener('abort', abort, { once: true });
        if (options.signal.aborted) { abort(); if (!config.ignoreAbort) return; }
      }
      Promise.resolve(result).then(value => { received = value; resolve(value); }, reject);
    });
  }
  const locationPath = config.pathname || '/cam';
  const window = new Events();
  const globals = { window, document, navigator: {}, console,
    location: { pathname: locationPath, search: config.search || '', origin: 'https://phone.test',
      href: 'https://phone.test' + locationPath, reload() { h.reloaded = true; } },
    URL: FakeURL, TextDecoder, Uint8Array, AbortController,
    atob: value => Buffer.from(value, 'base64').toString('binary'),
    Date: class extends Date { static now() { return h.now; } },
    fetch, setTimeout: (fn, delay) => setTimer(fn, delay, 0),
    setInterval: (fn, delay) => setTimer(fn, delay, delay),
    clearTimeout: id => h.timers.delete(id), clearInterval: id => h.timers.delete(id),
    VideoDecoder, EncodedVideoChunk: class { constructor(value) { Object.assign(this, value); } },
    ReadableStream, MediaSource, isSecureContext: config.secure !== false,
    innerWidth: 1000, innerHeight: 800
  };
  Object.assign(window, globals);
  if (config.noWC) { delete window.VideoDecoder; delete globals.VideoDecoder; }
  if (config.noMSE) { delete window.MediaSource; delete globals.MediaSource; }
  h.window = window;
  vm.runInNewContext(script, globals, { filename: htmlPath, timeout: 1000 });
  h.count = suffix => h.requests.filter(r => r.url.endsWith(suffix)).length;
  h.reload = () => h.el('bReload').click();
  h.message = () => {
    const text = el => [el.textContent, ...el.children.map(text)].join('\n');
    return text(h.el('msg'));
  };
  return h;
}

for (const pathname of ['/cam', '/screen', '/screen/index.html']) {
  test(`${pathname}: actual WC script keeps static screen and metadata heartbeat alive for 30 seconds`, async () => {
    const h = browser({ pathname, fragmentInit: true });
    await settle();
    assert.equal(h.decoders.length, 1);
    assert.equal(h.draws.length, 1);
    assert.ok(h.frames.every(f => f.closed));
    await h.advance(30000);
    assert.equal(h.count('/frames'), 1, 'static screens must not reconnect every six seconds');
    assert.ok(h.count('/info') >= 7, 'WC must poll /info after successful startup');
    assert.match(h.el('stats').textContent, /画面静止.*直连/);
    const base = pathname.replace(/\/index\.html$/, '') + '/';
    assert.equal(h.el('lnkInfo').href, base + 'info');
    assert.equal(h.el('lnkTs').href, base + 'live.ts');
    assert.equal(h.el('lnkRaw').href, base + 'stream.h264');
    assert.ok(h.requests.every(r => r.url.startsWith(base)));
  });
}

test('a camera with no new frames reconnects despite healthy /info', async () => {
  const h = browser({ info: { source: 'camera', lastFrameAgeMs: 10000 } });
  await h.advance(8000);
  assert.equal(h.count('/frames'), 2);
  assert.ok(h.count('/abr?stall=1') > 0);
});

test('hasFrame=false never grants the static-screen exemption', async () => {
  const h = browser({ info: { hasFrame: false } });
  await h.advance(8000);
  assert.equal(h.count('/frames'), 2);
});

test('lost /info heartbeat eventually reconnects a static screen', async () => {
  let infos = 0;
  const h = browser({ fetch(url) {
    if (url.endsWith('/info') && ++infos > 1) return { ok: false, status: 503 };
  } });
  await h.advance(14000);
  assert.ok(h.count('/frames') >= 2);
});

for (const change of ['epoch', 'sessionId', 'width', 'height', 'codec']) {
  test(`changing ${change} reconnects WC and configures fresh SPS/PPS`, async () => {
    const h = browser();
    await settle();
    const old = h.decoders[0];
    const before = Array.from(old.config.description);
    if (change === 'sessionId') h.info.sessionId = 'share-2';
    else if (change === 'codec') h.info.codec = 'avc1.4D401F';
    else h.info[change] += 1;
    h.sps = Buffer.from([0x67, 0x4d, 0x40, 0x1f]);
    h.pps = Buffer.from([0x68, 0xee, 0x3c, 0x80]);
    await h.advance(5000);
    assert.equal(h.count('/frames'), 2);
    assert.equal(old.state, 'closed');
    assert.ok(h.readers[0].cancels > 0);
    const fresh = h.decoders[1];
    assert.notDeepEqual(Array.from(fresh.config.description), before);
    assert.equal(fresh.config.description[1], 0x4d);
    assert.deepEqual(Array.from(fresh.config.description).slice(-4), Array.from(h.pps));
    assert.equal(fresh.config.optimizeForLatency, true);
  });
}

test('decoder error falls back to MSE and manual reconnect retries WC', async () => {
  const h = browser();
  await settle();
  h.decoders[0].error();
  await h.advance(1000);
  assert.equal(h.count('/frames'), 1);
  assert.equal(h.count('/mse/init.mp4'), 1);
  assert.equal(h.sources.length, 1);
  assert.equal(h.buffers[0].appended.length, 2, 'MSE must append init and real media');
  assert.equal(h.el('cv').style.display, 'none');
  assert.equal(h.el('v').style.display, '');
  h.reload();
  await h.advance(1000);
  assert.equal(h.count('/frames'), 2);
  assert.equal(h.el('cv').style.display, 'block');
});

test('synchronous decode exceptions also enter MSE without endless WC retries', async () => {
  const h = browser({ failDecode: true });
  await h.advance(1000);
  assert.equal(h.count('/frames'), 1);
  assert.equal(h.count('/mse/init.mp4'), 1);
  assert.equal(h.buffers[0].appended.length, 2);
});

test('decode queue is bounded and resumes only at a key frame after reset', async () => {
  const h = browser({ firstFrame: false, autoOutput: false });
  await settle();
  const reader = h.readers[0];
  reader.push(Buffer.concat([
    packet(false, 0, 0), packet(true, 1, 1), packet(false, 2, 2),
    packet(false, 3, 3), packet(false, 4, 4), packet(false, 5, 5),
    packet(false, 6, 6), packet(true, 7, 7), packet(false, 8, 8)
  ]));
  await settle();
  const decoder = h.decoders[0];
  assert.equal(decoder.maxQueue, 4);
  assert.equal(decoder.resets, 1);
  assert.deepEqual(decoder.decoded.map(chunk => chunk.data[4]), [1, 2, 3, 4, 7, 8]);
  assert.equal(h.count('/frames'), 1);
});

test('late old WC packets, output and errors cannot change a new session', async () => {
  const h = browser({ ignoreCancel: true, ignoreAbort: true });
  await settle();
  const old = h.decoders[0], reader = h.readers[0];
  h.reload();
  await h.advance(1000);
  const fresh = h.decoders[1], draws = h.draws.length, count = fresh.decoded.length;
  const readCount = reader.reads;
  reader.push(packet(true, 777, 77));
  const staleFrame = old.output();
  old.error();
  await settle();
  assert.equal(staleFrame.closed, true);
  assert.equal(h.draws.length, draws);
  assert.equal(fresh.decoded.length, count);
  assert.equal(reader.reads, readCount, 'old pump must not read from the new reader');
  assert.equal(h.count('/frames'), 2);
  assert.equal(h.count('/mse/init.mp4'), 0);
});

test('late old WC handshake cannot start MSE or replace the new decoder', async () => {
  const pending = deferred();
  let calls = 0;
  const h = browser({ ignoreAbort: true, fetch(url) {
    if (url.endsWith('/frames') && ++calls === 1) return pending.promise;
  } });
  await settle();
  h.reload();
  await h.advance(1000);
  const fresh = h.decoders[0];
  pending.resolve(h.makeFrames());
  await settle();
  assert.equal(h.decoders.length, 1);
  assert.equal(fresh.state, 'configured');
  assert.equal(h.count('/mse/init.mp4'), 0);
});

test('clean frame EOF reconnects WC instead of permanently forcing MSE', async () => {
  const h = browser();
  await settle();
  h.readers[0].end();
  await h.advance(1000);
  assert.equal(h.count('/frames'), 2);
  assert.equal(h.count('/mse/init.mp4'), 0);
});

test('fragmented binary packets decode only after all bytes arrive', async () => {
  const h = browser({ firstFrame: false });
  await settle();
  const bytes = packet(true, 1234, 88);
  h.readers[0].push(bytes.subarray(0, 3));
  await settle();
  assert.equal(h.decoders[0].decoded.length, 0);
  h.readers[0].push(bytes.subarray(3, 11));
  await settle();
  assert.equal(h.decoders[0].decoded.length, 0);
  h.readers[0].push(bytes.subarray(11));
  await settle();
  assert.equal(h.decoders[0].decoded[0].timestamp, 1234000);
  assert.equal(h.decoders[0].decoded[0].data[4], 88);
});

test('malformed frame length switches to MSE and closes the reader', async () => {
  const h = browser();
  await settle();
  h.readers[0].push(Buffer.alloc(9));
  await h.advance(1000);
  assert.equal(h.count('/mse/init.mp4'), 1);
  assert.ok(h.readers[0].cancels > 0);
});

for (const reason of ['failConfigure', 'noCanvas']) {
  test(`${reason}: WC initialization failure closes its stream before MSE`, async () => {
    const h = browser({ [reason]: true });
    await settle();
    assert.equal(h.count('/mse/init.mp4'), 1);
    assert.ok(h.readers[0].cancels > 0);
    assert.equal(h.buffers[0].appended.length, 2);
  });
}

test('a stalled WC handshake times out and falls back to MSE', async () => {
  const h = browser({ fetch(url, request, state) {
    if (url.endsWith('/frames')) return state.makeFrames({ header: false, firstFrame: false });
  } });
  await h.advance(5000);
  assert.equal(h.count('/mse/init.mp4'), 1);
  assert.ok(h.readers[0].cancels > 0);
});

test('incoming packets without decoder output cannot hide behind screen heartbeat', async () => {
  const h = browser();
  await settle();
  h.autoOutput = false;
  await h.advance(5000);
  h.readers[0].push(packet(true, 5000, 2));
  await h.advance(2000);
  assert.equal(h.count('/mse/init.mp4'), 1);
});

test('explicit MSE shares metadata polling and permits a static screen', async () => {
  const h = browser({ search: '?mode=mse' });
  await h.advance(30000);
  assert.equal(h.count('/frames'), 0);
  assert.equal(h.count('/mse/init.mp4'), 1);
  assert.ok(h.count('/info') >= 7);
  assert.equal(h.sources.length, 1);
  assert.ok(h.playCalls > 0);
});

for (const mode of ['wc', 'mse']) {
  const endpoint = mode === 'wc' ? '/frames' : '/mse/init.mp4';
  test(`${mode}: real static screen with growing frame age stays connected for two minutes`, async () => {
    const h = browser({ search: `?mode=${mode}` });
    await h.advance(120000);
    assert.equal(h.count(endpoint), 1);
    assert.ok(h.count('/info') >= 25);
    assert.equal(h.count('/abr?stall=1'), 0);
    assert.match(h.el('stats').textContent, /画面静止/);
  });

  test(`${mode}: pending media reconnects when /info keeps reporting newly encoded frames`, async () => {
    const h = browser({ search: `?mode=${mode}`, info: { lastFrameAgeMs: 0 } });
    await h.advance(19000);
    assert.equal(h.count(endpoint), 1, 'allow normal network delay and key-frame segmentation');
    const media = h.requests.find(r => r.url.includes(mode === 'wc' ? '/frames' : '/mse/seg?n=2'));
    await h.advance(6000);
    assert.equal(h.count(endpoint), 2, 'fresh control heartbeats must not hide stalled media');
    assert.equal(media.aborted, true);
    assert.ok(h.count('/abr?stall=1') > 0);
    if (mode === 'wc') assert.ok(h.readers[0].cancels > 0);
    await h.advance(95000);
    assert.ok(h.count(endpoint) > 2, 'a stalled channel must not remain exempt for two minutes');
  });

  test(`${mode}: legacy heartbeat without frame age grants only bounded media grace`, async () => {
    const h = browser({ search: `?mode=${mode}`, info: { lastFrameAgeMs: undefined } });
    await h.advance(19000);
    assert.equal(h.count(endpoint), 1);
    await h.advance(6000);
    assert.equal(h.count(endpoint), 2);
  });

  test(`${mode}: delayed /info snapshots do not invent new server frames on a static screen`, async () => {
    let infos = 0;
    const h = browser({ search: `?mode=${mode}`, fetch(url, request, state) {
      if (!url.endsWith('/info') || ++infos === 1) return;
      const snapshot = { ...state.info, lastFrameAgeMs: state.now - state.lastServerFrameAt };
      return new Promise(resolve => state.window.setTimeout(() => resolve({
        ok: true, json: async () => snapshot
      }), 3500));
    } });
    await h.advance(120000);
    assert.equal(h.count(endpoint), 1, 'subtract the /info response latency before comparing frame times');
    assert.equal(h.count('/abr?stall=1'), 0);
  });

  test(`${mode}: late media arrival restarts the network and segmentation grace period`, async () => {
    const body = deferred();
    let segments = 0;
    const h = browser({ search: `?mode=${mode}`, info: { lastFrameAgeMs: 0 }, fetch(url) {
      if (url.includes('/mse/seg?') && ++segments === 2) {
        const result = response([], { 'X-Epoch': 1, 'X-Seg-Index': 2 });
        result.arrayBuffer = () => body.promise;
        return result;
      }
    } });
    await h.advance(18000);
    assert.equal(h.count(endpoint), 1);
    if (mode === 'wc') h.readers[0].push(packet(false, 18000, 2));
    else body.resolve(Uint8Array.from([4, 5, 6]).buffer);
    await h.advance(19000);
    assert.equal(h.count(endpoint), 1, 'measure silence from the last complete media arrival, not startup');
    await h.advance(6000);
    assert.equal(h.count(endpoint), 2);
  });
}

for (const duration of [1 / 30, 0.2, 0.5]) {
  test(`MSE starts a static screen from a ${duration}s first fragment without a startup reconnect loop`, async () => {
    const h = browser({ search: '?mode=mse', segmentDuration: duration });
    await settle();
    assert.equal(h.playCalls, 1, 'a decodable screen fragment must not wait for further screen changes');
    assert.equal(h.el('v').paused, false);
    await h.advance(120000);
    assert.equal(h.count('/mse/init.mp4'), 1);
    assert.equal(h.playCalls, 1);
    assert.equal(h.count('/abr?stall=1'), 0);
  });
}

test('MSE camera startup still waits for the configured target buffer', async () => {
  const h = browser({ search: '?mode=mse', info: { source: 'camera' }, segmentDuration: 0.2 });
  await h.advance(10000);
  assert.equal(h.playCalls, 0);
  assert.equal(h.count('/mse/init.mp4'), 1);
});

test('MSE duplicate segments do not mask a stalled media channel', async () => {
  const h = browser({ search: '?mode=mse', info: { lastFrameAgeMs: 0 }, fetch(url) {
    if (url.includes('/mse/seg?')) return response([1, 2, 3], { 'X-Epoch': 1, 'X-Seg-Index': 1 });
  } });
  await h.advance(25000);
  assert.equal(h.count('/mse/init.mp4'), 2);
  assert.ok(h.count('/abr?stall=1') > 0);
  assert.equal(h.buffers[0].appended.length, 2, 'do not treat repeated media as new progress');
});

test('late old MSE segment bodies never append to the new source buffer', async () => {
  const body = deferred();
  let segments = 0;
  const h = browser({ search: '?mode=mse', ignoreAbort: true, fetch(url) {
    if (url.includes('/mse/seg?') && ++segments === 1) {
      const result = response([], { 'X-Epoch': 1, 'X-Seg-Index': 99 });
      result.arrayBuffer = () => body.promise;
      return result;
    }
  } });
  await settle();
  h.reload();
  await h.advance(1000);
  const fresh = h.buffers[1], appended = fresh.appended.length;
  body.resolve(Uint8Array.from([77, 77]).buffer);
  await settle();
  assert.equal(fresh.appended.length, appended);
  assert.equal(h.buffers[0].appended.length, 1);
  assert.ok(h.requests.some(r => r.url.endsWith('/mse/seg?n=2')));
  assert.ok(!h.requests.some(r => r.url.endsWith('/mse/seg?n=100')));
});

test('late old MSE updateend cannot launch another pump in a new session', async () => {
  const h = browser({ search: '?mode=mse', holdAppend: 1 });
  await settle();
  const old = h.buffers[0];
  h.reload();
  await h.advance(1000);
  const before = h.requests.filter(r => r.url.includes('/mse/seg?')).length;
  old.finish();
  await settle();
  assert.equal(h.sources.length, 2);
  assert.equal(h.requests.filter(r => r.url.includes('/mse/seg?')).length, before);
  assert.equal(h.buffers[1].appended.length, 2);
});

test('late old /info cannot change the new title or request another reconnect', async () => {
  const pending = deferred();
  let infos = 0;
  const h = browser({ ignoreAbort: true, fetch(url) {
    if (url.endsWith('/info') && ++infos === 2) return pending.promise;
  } });
  await h.advance(5000);
  h.reload();
  await h.advance(1000);
  pending.resolve({ ok: true, json: async () => ({ width: 99, height: 99, name: 'stale', epoch: 99 }) });
  await settle();
  assert.match(h.el('title').textContent, /Test phone/);
  assert.equal(h.count('/frames'), 2);
});

test('delayed autoplay rejection cannot cover a new MSE session', async () => {
  const pending = deferred();
  const h = browser({ search: '?mode=mse', play: () => pending.promise });
  await settle();
  h.reload();
  await h.advance(1000);
  const before = h.message();
  pending.reject(new Error('old play interrupted'));
  await h.advance(500);
  assert.equal(h.message(), before);
  assert.doesNotMatch(h.message(), /点一下开始播放/);
});

test('pagehide invalidates a session; bfcache pageshow starts a fresh one', async () => {
  const h = browser();
  await settle();
  h.window.emit('pagehide');
  assert.equal(h.decoders[0].state, 'closed');
  assert.ok(h.readers[0].cancels > 0);
  const count = h.count('/info');
  await h.advance(10000);
  assert.equal(h.count('/info'), count);
  h.window.emit('pageshow', { persisted: true });
  await settle();
  assert.equal(h.count('/frames'), 2);
});

test('MSE epoch change cancels the mismatched body and obtains a fresh init', async () => {
  let first = true, mismatched;
  const h = browser({ search: '?mode=mse', fetch(url, request, state) {
    if (url.includes('/mse/seg?') && first) {
      first = false;
      state.info.epoch = 2;
      return mismatched = response([9], { 'X-Epoch': 2, 'X-Seg-Index': 99 });
    }
  } });
  await h.advance(1000);
  assert.equal(mismatched.body.cancels, 1);
  assert.equal(h.count('/mse/init.mp4'), 2);
  assert.equal(h.sources[0].readyState, 'ended');
  assert.equal(h.buffers[0].appended.length, 1);
  assert.equal(h.buffers[1].appended.length, 2);
});

test('MSE sessionId changes are detected even when the first /info failed', async () => {
  let infos = 0;
  const h = browser({ search: '?mode=mse', fetch(url) {
    if (url.endsWith('/info') && ++infos === 1) return { ok: false, status: 503 };
  } });
  await h.advance(5000);
  assert.equal(h.count('/mse/init.mp4'), 1);
  h.info.sessionId = 'replacement-share';
  await h.advance(5000);
  assert.equal(h.count('/mse/init.mp4'), 2);
});

test('MSE network body rejection retries instead of terminating its pump', async () => {
  let first = true;
  const h = browser({ search: '?mode=mse', fetch(url) {
    if (url.includes('/mse/seg?') && first) {
      first = false;
      const result = response([]);
      result.arrayBuffer = async () => { throw new Error('connection reset during body'); };
      return result;
    }
  } });
  await h.advance(250);
  assert.equal(h.buffers[0].appended.length, 2);
  assert.ok(h.playCalls > 0);
});

test('stalled MSE init request is aborted and recovered by the first-frame watchdog', async () => {
  let first = true;
  const h = browser({ search: '?mode=mse', fetch(url) {
    if (url.endsWith('/mse/init.mp4') && first) { first = false; return new Promise(() => {}); }
  } });
  await h.advance(21000);
  assert.equal(h.count('/mse/init.mp4'), 2);
  assert.equal(h.requests.find(r => r.url.endsWith('/mse/init.mp4')).aborted, true);
  assert.equal(h.buffers[0].appended.length, 2);
});

test('late old sourceopen does not attach a buffer to the new MediaSource', async () => {
  const h = browser({ search: '?mode=mse', holdOpen: true });
  await settle();
  const old = h.sources[0];
  h.reload();
  await h.advance(1000);
  const fresh = h.sources[1];
  fresh.open();
  await settle();
  old.open();
  await settle();
  assert.equal(h.buffers.length, 1);
  assert.equal(h.buffers[0].source, fresh);
  assert.equal(h.buffers[0].appended.length, 2);
});

test('MSE media errors recover even while screen metadata stays healthy', async () => {
  const h = browser({ search: '?mode=mse' });
  await settle();
  h.el('v').error = new Error('media decode error');
  await h.advance(2000);
  assert.equal(h.count('/mse/init.mp4'), 2);
});

test('a pending decoder queue detects silent failure even within the last draw millisecond', async () => {
  const h = browser();
  await settle();
  h.autoOutput = false;
  h.readers[0].push(packet(false, 2, 2));
  await h.advance(7000);
  assert.equal(h.count('/mse/init.mp4'), 1);
});

test('legacy WC init without identity fields still uses X-Epoch and initial /info', async () => {
  const h = browser({ fetch(url, request, state) {
    if (url.endsWith('/frames')) return state.makeFrames({ init: { epoch: undefined, sessionId: undefined } });
  } });
  await h.advance(5000);
  assert.equal(h.count('/frames'), 1);
  h.info.epoch = 2;
  await h.advance(5000);
  assert.equal(h.count('/frames'), 2);
});

for (const invalid of ['sps', 'json', 'oversized']) {
  test(`invalid WC ${invalid} initialization cancels the reader and falls back`, async () => {
    const h = browser({ fetch(url, request, state) {
      if (!url.endsWith('/frames')) return;
      if (invalid === 'sps') return state.makeFrames({ init: { sps: '' } });
      const result = state.makeFrames({ header: false, firstFrame: false });
      result.reader.push(invalid === 'json' ? Buffer.from('{invalid}\n') : Buffer.alloc(65537));
      return result;
    } });
    await settle();
    assert.equal(h.count('/mse/init.mp4'), 1);
    assert.ok(h.readers[0].cancels > 0);
  });
}

test('MSE quota recovery preserves the segment and continues playback', async () => {
  const h = browser({ search: '?mode=mse', quotaFailures: 1 });
  await settle();
  assert.equal(h.buffers[0].appended.length, 2);
  assert.ok(h.playCalls > 0);
});

test('autoplay gate still works for the current MSE session', async () => {
  const h = browser({ search: '?mode=mse', play(state) {
    if (state.playCalls === 1) return Promise.reject(new Error('gesture required'));
    state.el('v').paused = false;
    state.el('v').emit('playing');
    return Promise.resolve();
  } });
  await h.advance(500);
  assert.match(h.message(), /点一下开始播放/);
  h.el('msg').children.find(el => el.className === 'row').children[0].click();
  await settle();
  assert.equal(h.el('msg').className, '');
  assert.equal(h.el('v').paused, false);
});

test('repeated clean disconnects stop at the retry limit and manual retry remains available', async () => {
  const h = browser();
  await settle();
  for (let i = 0; i < 21; i++) {
    h.readers.at(-1).end();
    await h.advance(1000);
  }
  assert.match(h.message(), /已停止自动重试/);
  const count = h.count('/frames');
  await h.advance(10000);
  assert.equal(h.count('/frames'), count);
  h.reload();
  await settle();
  assert.equal(h.count('/frames'), count + 1);
});

test('existing controls and sharing guidance remain usable', async () => {
  const h = browser({ noWC: true, noMSE: true });
  await settle();
  assert.match(h.message(), /这个浏览器播不了实时流/);
  h.el('bMute').click();
  assert.equal(h.el('v').muted, false);
  h.document.emit('keydown', { key: 'M' });
  assert.equal(h.el('v').muted, true);
  assert.equal(h.el('lnkRaw').href, '/cam/stream.h264');
  assert.doesNotMatch(h.message(), /留在前台/);
});
