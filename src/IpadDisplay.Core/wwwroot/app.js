// iPad Display web client.
// WebSocket -> WebCodecs VideoDecoder -> <canvas>. Reconnects forever; recovers from decoder errors by
// rebuilding the decoder and asking the host to replay the current GOP.
'use strict';

(() => {
  const BUILD_ID = '__BUILD_ID__';
  const PROTOCOL = 1;
  const HEADER = 16;
  const PING_MS = 2000;
  const PONG_TIMEOUT_MS = 6500;
  const CONNECT_TIMEOUT_MS = 5000;
  // A GOP replay (late join / resync) legitimately bursts dozens of frames into the decoder, so only a
  // sustained backlog counts as overload; a hard cap protects memory.
  const OVERLOAD_QUEUE = 8;
  const OVERLOAD_MS = 1000;
  const HARD_QUEUE_CAP = 240;
  const STATS_MS = 5000;

  const canvas = document.getElementById('screen');
  const ctx = canvas.getContext('2d', { alpha: false, desynchronized: true });
  const statusEl = document.getElementById('status');
  const statusTitle = document.getElementById('status-title');
  const statusDetail = document.getElementById('status-detail');
  const statusCode = document.getElementById('status-code');
  const statusAction = document.getElementById('status-action');
  const hud = document.getElementById('hud');

  // ---------------------------------------------------------------- logging (forwarded to the host log)
  const logQueue = [];
  let lastLogFlush = 0;
  function log(level, ...args) {
    const msg = args.map(a => (a instanceof Error ? `${a.name}: ${a.message}` : typeof a === 'object' ? safeJson(a) : String(a))).join(' ');
    (console[level] || console.log).call(console, '[display]', msg);
    if (level === 'debug') return;
    logQueue.push({ level, msg: `${new Date().toISOString().slice(11, 23)} ${msg}` });
    if (logQueue.length > 300) logQueue.splice(0, logQueue.length - 300);
    flushLogs();
  }
  function safeJson(o) { try { return JSON.stringify(o); } catch { return String(o); } }
  function flushLogs() {
    if (!logQueue.length) return;
    if (state.ws && state.ws.readyState === WebSocket.OPEN) {
      while (logQueue.length) send({ t: 'log', ...logQueue.shift() });
      return;
    }
    // Socket down: fall back to HTTP POST at most every 5 s so problems while connecting are not lost.
    const now = Date.now();
    if (now - lastLogFlush < 5000) return;
    lastLogFlush = now;
    const batch = logQueue.splice(0, logQueue.length);
    fetch('/api/log', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(batch), keepalive: true })
      .catch(() => { logQueue.unshift(...batch.slice(-100)); });
  }
  window.addEventListener('error', e => {
    // Safari reports errors from outside our scripts (share sheet, extensions) as an opaque "Script error."
    // with no file/line; keep them, but as warnings so they do not look like client bugs.
    const opaque = e.message === 'Script error.' && !e.filename;
    log(opaque ? 'warn' : 'error', opaque ? 'opaque script error (no details from browser)' : 'window.onerror:',
      opaque ? '' : `${e.message} ${e.filename}:${e.lineno}:${e.colno}`, e.error && e.error.stack ? e.error.stack : '');
  });
  window.addEventListener('unhandledrejection', e => log('error', 'unhandledrejection:', e.reason && (e.reason.stack || e.reason.message || e.reason)));

  // ---------------------------------------------------------------- state
  const state = {
    ws: null,
    connecting: false,
    reconnectTimer: 0,
    reconnectDelay: 500,
    connectTimer: 0,
    lastPong: 0,
    pingId: 0,
    pingSent: new Map(),
    rtt: 0,
    caps: null,
    config: null,        // last config message from host
    gen: -1,
    decoder: null,
    waitingKey: true,
    resyncAt: 0,
    backlogSince: 0,
    overloadAt: 0,
    decoderErrors: 0,
    hevcErrors: 0,
    lastOutputAt: 0,
    keySentAt: 0,
    pendingFrame: null,
    pendingAt: 0,
    shownFrame: null,
    rafPending: false,
    hasPicture: false,
    hudOn: false,
    wakeLock: null,
    connectedOnce: false,
    // dropped = frames not decoded (wrong generation, waiting for keyframe, overload);
    // coalesced = decoded frames replaced by a newer one before the next screen refresh (not shown, by design).
    stats: { rxFrames: 0, rxBytes: 0, decoded: 0, drawn: 0, dropped: 0, coalesced: 0, reconnects: 0, resyncs: 0 },
    perf: newPerf(),
    decodeStart: new Map(),
    lastSlowLog: 0,
    lastScreenKey: '',
    window: { t: performance.now(), rxFrames: 0, rxBytes: 0, drawn: 0 },
    rates: { rxFps: 0, mbps: 0, drawFps: 0 },
  };

  // Timing accumulators for one stats window (ms): decode = chunk submitted -> frame out of the decoder,
  // rafWait = frame out -> drawn on the next animation frame, draw = drawImage duration.
  function newPerf() {
    return { decN: 0, decSum: 0, decMax: 0, waitN: 0, waitSum: 0, waitMax: 0, drawN: 0, drawSum: 0, drawMax: 0 };
  }
  function perfSummary(p) {
    const avg = (sum, n) => (n ? +(sum / n).toFixed(1) : 0);
    return {
      decodeMs: avg(p.decSum, p.decN), decodeMaxMs: +p.decMax.toFixed(1),
      rafWaitMs: avg(p.waitSum, p.waitN), rafWaitMaxMs: +p.waitMax.toFixed(1),
      drawMs: avg(p.drawSum, p.drawN), drawMaxMs: +p.drawMax.toFixed(1),
    };
  }

  // ---------------------------------------------------------------- status overlay
  function setStatus(title, detail = '', code = '') {
    statusTitle.textContent = title;
    statusDetail.textContent = detail;
    statusCode.textContent = code;
    statusAction.textContent = '';
    statusAction.onclick = null;
    statusEl.classList.remove('guide');
    statusEl.classList.remove('hidden');
    // Keep the last picture visible while reconnecting; only show a small badge over it.
    statusEl.classList.toggle('badge', state.hasPicture);
    statusEl.classList.toggle('center', !state.hasPicture);
  }
  function clearStatus() { statusEl.classList.add('hidden'); }

  // ---------------------------------------------------------------- capabilities
  async function detectCaps() {
    const caps = { h264: false, hevc: false };
    if (!('VideoDecoder' in window)) return caps;
    const test = async codec => {
      try { return !!(await VideoDecoder.isConfigSupported({ codec, optimizeForLatency: true })).supported; } catch { return false; }
    };
    caps.h264 = await test('avc1.640033');
    caps.hevc = (await test('hvc1.1.6.L153.B0')) && localStorage.getItem('hevcBroken') !== '1';
    return caps;
  }

  // ---------------------------------------------------------------- device approval (pairing)
  // A random secret identifies this iPad to the host. The host stores only its hash; the user allows the iPad
  // once on the PC (popup with the same six-digit code as shown here) and it is remembered until revoked there.
  function deviceToken() {
    let t = null;
    try { t = localStorage.getItem('deviceToken'); } catch { }
    if (t && /^[A-Za-z0-9_-]{22,128}$/.test(t)) return t;
    const b = new Uint8Array(32);
    crypto.getRandomValues(b);
    t = btoa(String.fromCharCode(...b)).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    try { localStorage.setItem('deviceToken', t); } catch { log('warn', 'localStorage unavailable: this iPad will be asked again next time'); }
    return t;
  }

  const PAIR_DENIED_TEXT = {
    denied: ['PC에서 연결을 거부했습니다', '다시 요청하려면 화면을 탭하세요.'],
    timeout: ['PC에서 응답이 없었습니다', 'PC 화면에 뜬 창에서 [허용]을 눌러야 합니다.\n다시 요청하려면 화면을 탭하세요.'],
    busy: ['지금은 연결을 요청할 수 없습니다', '잠시 후 화면을 탭해서 다시 요청하세요.'],
    revoked: ['이 iPad의 연결 허용이 해제되었습니다', 'PC의 설정 창에서 해제되었습니다. 다시 요청하려면 화면을 탭하세요.'],
  };

  function showPairBlocked() {
    const [title, detail] = PAIR_DENIED_TEXT[state.pairBlocked] || PAIR_DENIED_TEXT.denied;
    state.hasPicture = false;
    canvas.style.visibility = 'hidden';
    setStatus(title, detail);
  }

  // After a refusal we do not retry on our own (that would pop up the PC dialog again and again): a tap asks again.
  document.addEventListener('pointerup', () => {
    if (!state.pairBlocked) return;
    state.pairBlocked = null;
    state.reconnectDelay = 500;
    connect('retry pairing');
  }, true);

  // ---------------------------------------------------------------- connection
  function send(obj) {
    const ws = state.ws;
    if (ws && ws.readyState === WebSocket.OPEN) {
      try { ws.send(JSON.stringify(obj)); } catch (e) { log('warn', 'send failed', e); }
    }
  }

  function connect(why) {
    clearTimeout(state.reconnectTimer);
    clearTimeout(state.connectTimer);
    if (state.pairBlocked) { showPairBlocked(); return; }
    if (state.ws) { try { state.ws.onclose = null; state.ws.close(); } catch { } state.ws = null; }
    state.connecting = true;
    if (!state.hasPicture) setStatus('연결 중…', `${location.host}`);
    else setStatus('재연결 중…');
    log('info', `connecting (${why})`);
    let ws;
    try {
      ws = new WebSocket(`wss://${location.host}/ws`);
    } catch (e) {
      log('error', 'WebSocket constructor failed', e);
      scheduleReconnect('constructor failed');
      return;
    }
    ws.binaryType = 'arraybuffer';
    state.ws = ws;
    state.connectTimer = setTimeout(() => {
      if (ws.readyState !== WebSocket.OPEN) { log('warn', 'connect timeout'); dropConnection('connect timeout'); }
    }, CONNECT_TIMEOUT_MS);

    ws.onopen = () => {
      clearTimeout(state.connectTimer);
      state.connecting = false;
      state.lastPong = performance.now();
      const info = screenInfo();
      state.lastScreenKey = screenKey(info);
      send({ t: 'hello', protocol: PROTOCOL, buildId: BUILD_ID, codecs: state.caps, ua: navigator.userAgent, screen: info, deviceToken: deviceToken() });
      flushLogs();
      if (!state.hasPicture) setStatus('화면 기다리는 중…', '호스트에서 캡처를 시작하고 있습니다.');
    };
    ws.onmessage = ev => {
      state.lastPong = performance.now(); // any traffic proves liveness
      if (typeof ev.data === 'string') onControl(ev.data);
      else onVideo(ev.data);
    };
    ws.onerror = () => { /* onclose follows */ };
    ws.onclose = ev => {
      if (state.ws !== ws) return;
      log('info', `socket closed code=${ev.code} reason=${ev.reason || '-'}`);
      state.ws = null;
      scheduleReconnect(`closed ${ev.code}`);
    };
  }

  function dropConnection(why) {
    const ws = state.ws;
    state.ws = null;
    if (ws) { try { ws.onclose = null; ws.close(); } catch { } }
    scheduleReconnect(why);
  }

  function scheduleReconnect(why) {
    clearTimeout(state.reconnectTimer);
    if (document.visibilityState === 'hidden') return; // dormant until the app is visible again
    clearTimeout(state.connectTimer);
    if (state.pairBlocked) { state.connecting = false; showPairBlocked(); return; }
    state.connecting = false;
    state.stats.reconnects++;
    const delay = state.reconnectDelay;
    state.reconnectDelay = Math.min(5000, Math.round(state.reconnectDelay * 1.7));
    setStatus(state.hasPicture ? '재연결 중…' : '호스트에 연결할 수 없음',
      state.hasPicture ? '' : `${why}\n${Math.round(delay / 100) / 10}초 후 다시 시도합니다.\nPC에서 iPad Display 호스트가 실행 중인지 확인하세요.`);
    state.reconnectTimer = setTimeout(() => connect(why), delay);
  }

  // Liveness: ping every 2 s; no traffic for ~6.5 s => assume the connection is dead and reconnect.
  setInterval(() => {
    const ws = state.ws;
    if (!ws || ws.readyState !== WebSocket.OPEN) return;
    if (performance.now() - state.lastPong > PONG_TIMEOUT_MS) {
      log('warn', 'no traffic from host, reconnecting');
      dropConnection('timeout');
      return;
    }
    const id = ++state.pingId;
    state.pingSent.set(id, performance.now());
    if (state.pingSent.size > 20) state.pingSent.delete(state.pingSent.keys().next().value);
    send({ t: 'ping', id });
  }, PING_MS);

  // ---------------------------------------------------------------- control messages
  function onControl(text) {
    let m;
    try { m = JSON.parse(text); } catch { return; }
    switch (m.t) {
      case 'welcome':
        state.reconnectDelay = 500;
        if (m.buildId && m.buildId !== BUILD_ID && !BUILD_ID.startsWith('__')) maybeReload(m.buildId);
        break;
      case 'config':
        onConfig(m);
        break;
      case 'pong': {
        const t0 = state.pingSent.get(m.id);
        if (t0 !== undefined) { state.rtt = performance.now() - t0; state.pingSent.delete(m.id); }
        break;
      }
      case 'notice':
        log('info', 'host notice:', m.text);
        break;
      case 'pair':
        // Unknown iPad: the PC shows a popup with the same code.
        log('info', `waiting for approval on the PC (code ${m.code})`);
        state.pairing = true;
        state.hasPicture = false;
        setStatus('PC에서 이 iPad를 허용해 주세요', 'PC 화면에 뜬 창의 코드가 아래와 같은지 확인하고 [허용]을 누르세요.', m.code);
        break;
      case 'paired':
        if (state.pairing) log('info', `approved as ${m.deviceId}`);
        state.pairing = false;
        canvas.style.visibility = '';
        if (!state.hasPicture) setStatus('화면 기다리는 중…', '호스트에서 캡처를 시작하고 있습니다.');
        break;
      case 'pair-denied':
        log('warn', `pairing refused: ${m.reason}`);
        state.pairing = false;
        state.pairBlocked = m.reason || 'denied';
        showPairBlocked();
        break;
    }
  }

  function maybeReload(serverBuild) {
    // Host was updated: reload once to pick up the new client (guarded against reload loops).
    const key = 'reloadedFor';
    if (sessionStorage.getItem(key) === serverBuild) return;
    sessionStorage.setItem(key, serverBuild);
    log('info', `host build ${serverBuild} != client ${BUILD_ID}, reloading`);
    setTimeout(() => location.reload(), 200);
  }

  // ---------------------------------------------------------------- decoding
  function b64ToBytes(b64) {
    const bin = atob(b64);
    const out = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
    return out;
  }

  function onConfig(m) {
    state.config = m;
    state.gen = m.gen;
    log('info', `config gen=${m.gen} codec=${m.codec} encoder=${m.encoder}`);
    createDecoder();
  }

  function closeDecoder() {
    const d = state.decoder;
    state.decoder = null;
    if (d && d.state !== 'closed') { try { d.close(); } catch { } }
  }

  function createDecoder() {
    closeDecoder();
    const m = state.config;
    if (!m) return;
    state.waitingKey = true;
    state.lastOutputAt = 0;
    state.keySentAt = 0;
    const decoder = new VideoDecoder({
      output: frame => onDecoded(decoder, frame),
      error: e => onDecoderError(decoder, e),
    });
    state.decoder = decoder;
    try {
      decoder.configure({ codec: m.codec, description: b64ToBytes(m.description), optimizeForLatency: true });
    } catch (e) {
      onDecoderError(decoder, e);
    }
  }

  function onDecoderError(decoder, e) {
    if (decoder !== state.decoder) return; // error from a decoder we already replaced
    state.decoderErrors++;
    const codec = state.config ? state.config.codec : '?';
    log('error', `decoder error (${codec}):`, e && (e.message || e.name || e));
    closeDecoder();
    if (codec.startsWith('hvc1') || codec.startsWith('hev1')) {
      state.hevcErrors++;
      if (state.hevcErrors >= 2) {
        // HEVC claimed supported but does not actually work here: remember and ask the host for H.264.
        log('warn', 'HEVC decoding keeps failing; switching to H.264');
        localStorage.setItem('hevcBroken', '1');
        state.caps.hevc = false;
        send({ t: 'hello', protocol: PROTOCOL, buildId: BUILD_ID, codecs: state.caps, ua: navigator.userAgent, screen: screenInfo() });
        return;
      }
    }
    const backoff = Math.min(2000, 100 * state.decoderErrors);
    setTimeout(() => { if (!state.decoder && state.config) { createDecoder(); requestResync('decoder error'); } }, backoff);
  }

  function requestResync(reason) {
    const now = performance.now();
    if (now - state.resyncAt < 1000) return;
    state.resyncAt = now;
    state.stats.resyncs++;
    send({ t: 'resync', reason });
  }

  function onVideo(buf) {
    if (buf.byteLength < HEADER) return;
    const dv = new DataView(buf);
    if (dv.getUint8(0) !== 1) return;
    const key = (dv.getUint8(1) & 1) === 1;
    const gen = dv.getUint32(4, true);
    const ts = dv.getFloat64(8, true);
    state.stats.rxFrames++;
    state.stats.rxBytes += buf.byteLength;
    state.window.rxFrames++;
    state.window.rxBytes += buf.byteLength;

    const d = state.decoder;
    if (gen !== state.gen || !d || d.state !== 'configured') { state.stats.dropped++; return; }
    if (state.waitingKey && !key) { state.stats.dropped++; return; }
    const q = d.decodeQueueSize;
    if (q > OVERLOAD_QUEUE) { if (!state.backlogSince) state.backlogSince = performance.now(); } else state.backlogSince = 0;
    if (!key && (q > HARD_QUEUE_CAP || (state.backlogSince && performance.now() - state.backlogSince > OVERLOAD_MS))) {
      // Decoder cannot keep up: skip deltas until the next keyframe. If none comes (static desktop), the
      // watchdog asks for a GOP replay once the decoder has drained.
      state.stats.dropped++;
      state.waitingKey = true;
      state.backlogSince = 0;
      state.overloadAt = performance.now();
      log('warn', `decoder overloaded (queue ${q}), skipping to next keyframe`);
      return;
    }
    if (key) { state.waitingKey = false; if (!state.keySentAt) state.keySentAt = performance.now(); }
    try {
      if (state.decodeStart.size > 300) state.decodeStart.clear();
      state.decodeStart.set(ts, performance.now());
      d.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: ts, data: new Uint8Array(buf, HEADER) }));
    } catch (e) {
      onDecoderError(d, e);
    }
  }

  function onDecoded(decoder, frame) {
    if (decoder !== state.decoder) { frame.close(); return; }
    state.stats.decoded++;
    const now = performance.now();
    state.lastOutputAt = now;
    state.hevcErrors = 0;
    const t0 = state.decodeStart.get(frame.timestamp);
    if (t0 !== undefined) {
      state.decodeStart.delete(frame.timestamp);
      const p = state.perf, ms = now - t0;
      p.decN++; p.decSum += ms; if (ms > p.decMax) p.decMax = ms;
    }
    if (state.pendingFrame) { state.pendingFrame.close(); state.stats.coalesced++; }
    state.pendingFrame = frame;
    state.pendingAt = now;
    if (!state.rafPending) { state.rafPending = true; requestAnimationFrame(render); }
  }

  // Watchdog: a keyframe went in but nothing came out for 3 s => decoder is wedged; rebuild it.
  setInterval(() => {
    const d = state.decoder;
    if (!d) return;
    const now = performance.now();
    if (state.overloadAt && state.waitingKey && d.decodeQueueSize === 0 && now - state.overloadAt > 1500) {
      state.overloadAt = 0;
      requestResync('overload recovery');
    }
    if (!state.waitingKey) state.overloadAt = 0;
    if (!state.keySentAt) return;
    const ref = Math.max(state.lastOutputAt, state.keySentAt);
    if (state.lastOutputAt === 0 && now - state.keySentAt > 3000) {
      onDecoderError(d, new Error('no decoder output 3 s after keyframe'));
    } else if (d.decodeQueueSize > 0 && now - ref > 3000) {
      onDecoderError(d, new Error(`decoder stalled with ${d.decodeQueueSize} queued`));
    }
  }, 1000);

  // ---------------------------------------------------------------- rendering
  let lastCanvasW = 0, lastCanvasH = 0;
  function sizeCanvas() {
    const dpr = window.devicePixelRatio || 1;
    const w = Math.round(canvas.clientWidth * dpr);
    const h = Math.round(canvas.clientHeight * dpr);
    if (w !== lastCanvasW || h !== lastCanvasH) {
      canvas.width = w; canvas.height = h;
      lastCanvasW = w; lastCanvasH = h;
      ctx.fillStyle = '#000';
      ctx.fillRect(0, 0, w, h);
      return true;
    }
    return false;
  }

  function draw(frame) {
    const cw = canvas.width, ch = canvas.height;
    const fw = frame.displayWidth, fh = frame.displayHeight;
    const scale = Math.min(cw / fw, ch / fh);
    // Snap to 1:1 when within 1 % so a matching resolution is pixel-exact (text sharpness).
    const s = Math.abs(scale - 1) < 0.01 ? 1 : scale;
    const dw = Math.round(fw * s), dh = Math.round(fh * s);
    const dx = Math.floor((cw - dw) / 2), dy = Math.floor((ch - dh) / 2);
    state.drawRect = { dx, dy, dw, dh };
    ctx.imageSmoothingEnabled = s !== 1;
    ctx.imageSmoothingQuality = 'high';
    ctx.drawImage(frame, dx, dy, dw, dh);
  }

  function render() {
    state.rafPending = false;
    const f = state.pendingFrame;
    if (!f) return;
    state.pendingFrame = null;
    const p = state.perf;
    const t0 = performance.now();
    const wait = t0 - state.pendingAt;
    p.waitN++; p.waitSum += wait; if (wait > p.waitMax) p.waitMax = wait;
    sizeCanvas();
    try { draw(f); } catch (e) { log('error', 'draw failed', e); }
    const drawMs = performance.now() - t0;
    p.drawN++; p.drawSum += drawMs; if (drawMs > p.drawMax) p.drawMax = drawMs;
    if (state.shownFrame) state.shownFrame.close();
    state.shownFrame = f;
    state.stats.drawn++;
    state.window.drawn++;
    if (!state.hasPicture) { state.hasPicture = true; }
    if (!state.connecting && state.ws && state.ws.readyState === WebSocket.OPEN) clearStatus();
  }

  function redraw() {
    sizeCanvas();
    if (state.shownFrame) { try { draw(state.shownFrame); } catch { } }
  }
  window.addEventListener('resize', () => requestAnimationFrame(redraw));

  // Physical screen + current viewport in device pixels. The host uses it to switch a virtual display to the
  // iPad's resolution in the current orientation (2752x2064 landscape / 2064x2752 portrait on a 13" iPad Pro).
  // cw/ch = the area we actually draw into (below the status bar unless fullscreen): the host sizes a virtual
  // display to exactly this so the picture is 1:1.
  function screenInfo() {
    const dpr = window.devicePixelRatio || 1;
    return {
      w: Math.round(screen.width * dpr), h: Math.round(screen.height * dpr), dpr,
      vw: Math.round(innerWidth * dpr), vh: Math.round(innerHeight * dpr),
      cw: Math.round(canvas.clientWidth * dpr), ch: Math.round(canvas.clientHeight * dpr),
      standalone: !!navigator.standalone, fullscreen: isFullscreen(), displayHz: state.displayHz || 0,
    };
  }
  const screenKey = info => `${info.cw}x${info.ch}/${info.vw >= info.vh ? 'L' : 'P'}${info.w}x${info.h}`;

  // Fullscreen hides the iPad status bar. It needs a user gesture, so it is tried on the first tap.
  function isFullscreen() { return !!(document.fullscreenElement || document.webkitFullscreenElement); }
  function tryFullscreen() {
    if (isFullscreen() || state.fullscreenUnsupported) return;
    const el = document.documentElement;
    const req = el.requestFullscreen || el.webkitRequestFullscreen;
    if (!req) {
      state.fullscreenUnsupported = true;
      log('info', 'fullscreen API not available; drawing below the status bar');
      return;
    }
    try {
      const r = req.call(el);
      if (r && typeof r.then === 'function') r.catch(onFullscreenError);
    } catch (e) {
      onFullscreenError(e);
    }
  }
  function onFullscreenError(e) {
    state.fullscreenFailures = (state.fullscreenFailures || 0) + 1;
    log('info', 'fullscreen request failed', e && (e.message || e.name || e));
    if (state.fullscreenFailures >= 2) state.fullscreenUnsupported = true;
  }
  ['fullscreenchange', 'webkitfullscreenchange'].forEach(ev => document.addEventListener(ev, () => {
    log('info', isFullscreen() ? 'entered fullscreen' : 'left fullscreen');
    requestAnimationFrame(redraw);
    reportScreen();
  }));
  ['fullscreenerror', 'webkitfullscreenerror'].forEach(ev => document.addEventListener(ev, onFullscreenError));
  document.addEventListener('touchend', tryFullscreen, { passive: true });
  document.addEventListener('click', tryFullscreen);
  let screenTimer = 0;
  function reportScreen() {
    clearTimeout(screenTimer);
    screenTimer = setTimeout(() => {
      const info = screenInfo();
      const key = screenKey(info);
      if (key === state.lastScreenKey) return;
      state.lastScreenKey = key;
      log('info', `screen: ${info.vw}x${info.vh} viewport (${info.vw >= info.vh ? 'landscape' : 'portrait'})`);
      send({ t: 'screen', screen: info });
    }, 700);
  }
  window.addEventListener('resize', reportScreen);
  window.addEventListener('orientationchange', reportScreen);
  if (window.visualViewport) visualViewport.addEventListener('resize', () => requestAnimationFrame(redraw));

  // ---------------------------------------------------------------- lifecycle (sleep/wake, app switching)
  async function keepAwake() {
    try {
      if ('wakeLock' in navigator && document.visibilityState === 'visible' && !state.wakeLock) {
        state.wakeLock = await navigator.wakeLock.request('screen');
        state.wakeLock.addEventListener('release', () => { state.wakeLock = null; });
      }
    } catch (e) {
      log('debug', 'wake lock unavailable', e);
    }
  }

  // P4 120 Hz experiment: how fast does the browser actually refresh the page? (iPad Safari caps
  // requestAnimationFrame at 60 Hz unless its 60 fps preference is turned off.) Median of ~90 frame intervals.
  function measureRefresh() {
    const times = [];
    const step = t => {
      times.push(t);
      if (times.length < 90) { requestAnimationFrame(step); return; }
      const d = times.slice(1).map((v, i) => v - times[i]).sort((a, b) => a - b);
      const median = d[Math.floor(d.length / 2)];
      const hz = median > 0 ? Math.round(1000 / median) : 0;
      if (hz && hz !== state.displayHz) {
        state.displayHz = hz;
        log('info', `display refresh ~${hz} Hz (median frame interval ${median.toFixed(2)} ms)`);
        state.lastScreenKey = ''; // force a screen report so the host learns it
        reportScreen();
      }
    };
    requestAnimationFrame(step);
  }

  // Closing the app / switching away = "monitor off": disconnect right away so the host starts its
  // grace timer (then detaches the virtual display). Coming back reconnects immediately.
  function goDormant() {
    clearTimeout(state.reconnectTimer);
    clearTimeout(state.connectTimer);
    const ws = state.ws;
    state.ws = null;
    if (ws) {
      log('info', 'hidden: disconnecting');
      try { ws.onclose = null; ws.close(1000, 'app hidden'); } catch { }
    }
  }
  window.addEventListener('pagehide', goDormant);

  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden') { goDormant(); return; }
    if (document.visibilityState !== 'visible') return;
    log('info', 'became visible');
    measureRefresh();
    keepAwake();
    const ws = state.ws;
    if (!ws || ws.readyState > WebSocket.OPEN) {
      state.reconnectDelay = 500;
      connect('visible');
    } else if (ws.readyState === WebSocket.OPEN) {
      // The socket may be a zombie after iPadOS suspended us; a quick ping settles it.
      state.lastPong = Math.min(state.lastPong, performance.now() - PONG_TIMEOUT_MS + 2500);
      send({ t: 'ping', id: ++state.pingId });
      if (state.decoder) requestResync('visible');
    }
  });
  window.addEventListener('pageshow', e => { if (e.persisted) connect('pageshow'); });
  window.addEventListener('online', () => { state.reconnectDelay = 500; if (!state.ws) connect('online'); });
  document.addEventListener('touchstart', () => keepAwake(), { passive: true });

  // ---------------------------------------------------------------- input (P2: touch -> mouse)
  // Gestures are recognised here; the host only executes mouse primitives at frame-relative positions.
  //   1 finger:  tap = left click (double tap snaps to the first tap for a reliable double click),
  //              drag = left-button drag, long press = right click
  //   2 fingers: move = scroll (natural direction), quick tap = right click
  //   3 fingers: reserved (tap toggles the HUD)
  const TAP_SLOP = 10;            // CSS px a finger may wander and still count as a tap / long press
  const LONG_PRESS_MS = 550;
  const DOUBLE_TAP_MS = 400, DOUBLE_TAP_SNAP = 30;
  const TWO_FINGER_TAP_MS = 300;
  const WHEEL_PER_PX = 3;         // WHEEL_DELTA units per CSS px (one 120 notch ~ 40 px of finger travel)
  const inp = { pointers: new Map(), mode: 'idle', start: null, last: null, timer: 0, lastTap: null, prev: null, acc: { x: 0, y: 0 }, twoAt: 0, twoMoved: false };

  function toFrame(clientX, clientY) {
    const r = state.drawRect;
    if (!r || !r.dw || !r.dh) return null;
    const box = canvas.getBoundingClientRect();
    const dpr = window.devicePixelRatio || 1;
    return { x: ((clientX - box.left) * dpr - r.dx) / r.dw, y: ((clientY - box.top) * dpr - r.dy) / r.dh };
  }
  function sendIn(e, p, extra) {
    if (!p) return;
    send({ t: 'in', e, x: +p.x.toFixed(6), y: +p.y.toFixed(6), ...extra });
    state.stats.inputs = (state.stats.inputs || 0) + 1;
  }
  const dist = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
  function centroid() {
    let x = 0, y = 0;
    for (const p of inp.pointers.values()) { x += p.x; y += p.y; }
    const n = Math.max(1, inp.pointers.size);
    return { x: x / n, y: y / n };
  }
  function cancelLongPress() { clearTimeout(inp.timer); inp.timer = 0; }
  function endDrag() {
    if (inp.mode === 'drag' && inp.last) sendIn('up', toFrame(inp.last.x, inp.last.y), { b: 0 });
  }

  function onPointerDown(ev) {
    if (ev.pointerType === 'mouse') return onMouse(ev);
    if (ev.pointerType === 'pen') return onPen(ev);
    if (palmRejected()) return;
    ev.preventDefault();
    try { canvas.setPointerCapture(ev.pointerId); } catch { }
    inp.pointers.set(ev.pointerId, { x: ev.clientX, y: ev.clientY });
    const n = inp.pointers.size;
    if (n === 1) {
      inp.mode = 'pending';
      inp.start = { x: ev.clientX, y: ev.clientY, t: performance.now() };
      inp.last = inp.start;
      sendIn('move', toFrame(ev.clientX, ev.clientY));
      cancelLongPress();
      inp.timer = setTimeout(() => {
        if (inp.mode !== 'pending') return;
        const p = toFrame(inp.start.x, inp.start.y);
        sendIn('down', p, { b: 1 });
        sendIn('up', p, { b: 1 });
        inp.mode = 'consumed';
        flash(inp.start.x, inp.start.y);
      }, LONG_PRESS_MS);
    } else if (n === 2) {
      cancelLongPress();
      endDrag();
      inp.mode = 'two';
      inp.twoAt = performance.now();
      inp.twoMoved = false;
      inp.prev = centroid();
      inp.twoStart = inp.prev;
      inp.acc = { x: 0, y: 0 };
    } else {
      cancelLongPress();
      endDrag();
      inp.mode = 'multi';
    }
  }

  function onPointerMove(ev) {
    if (ev.pointerType === 'mouse') return onMouse(ev);
    if (ev.pointerType === 'pen') return onPen(ev);
    if (!inp.pointers.has(ev.pointerId)) return;
    inp.pointers.set(ev.pointerId, { x: ev.clientX, y: ev.clientY });
    if (inp.mode === 'pending' && dist(inp.start, { x: ev.clientX, y: ev.clientY }) > TAP_SLOP) {
      cancelLongPress();
      inp.mode = 'drag';
      sendIn('down', toFrame(inp.start.x, inp.start.y), { b: 0 });
    }
    if (inp.mode === 'drag') {
      inp.last = { x: ev.clientX, y: ev.clientY };
      sendIn('move', toFrame(ev.clientX, ev.clientY));
    } else if (inp.mode === 'two') {
      const c = centroid();
      if (dist(c, inp.twoStart) > TAP_SLOP) inp.twoMoved = true;
      inp.acc.y += (c.y - inp.prev.y) * WHEEL_PER_PX;   // fingers up -> content up -> wheel down (negative)
      inp.acc.x += -(c.x - inp.prev.x) * WHEEL_PER_PX;  // fingers left -> content left -> scroll right
      inp.prev = c;
      const dy = Math.trunc(inp.acc.y), dx = Math.trunc(inp.acc.x);
      if (dy || dx) {
        inp.acc.y -= dy;
        inp.acc.x -= dx;
        sendIn('wheel', toFrame(c.x, c.y), { dy, dx });
      }
    }
  }

  function onPointerUp(ev) {
    if (ev.pointerType === 'mouse') return onMouse(ev);
    if (ev.pointerType === 'pen') return onPen(ev);
    if (!inp.pointers.has(ev.pointerId)) return;
    const centre = centroid();
    inp.pointers.delete(ev.pointerId);
    const left = inp.pointers.size;
    const now = performance.now();
    if (inp.mode === 'pending' && left === 0) {
      cancelLongPress();
      if (ev.type === 'pointercancel') { inp.mode = 'idle'; return; }
      let pt = { x: inp.start.x, y: inp.start.y };
      if (inp.lastTap && now - inp.lastTap.t < DOUBLE_TAP_MS && dist(inp.lastTap, pt) < DOUBLE_TAP_SNAP) pt = inp.lastTap;
      const p = toFrame(pt.x, pt.y);
      sendIn('down', p, { b: 0 });
      sendIn('up', p, { b: 0 });
      inp.lastTap = { x: pt.x, y: pt.y, t: now };
    } else if (inp.mode === 'drag' && left === 0) {
      endDrag();
    } else if (inp.mode === 'two' && left <= 1) {
      if (!inp.twoMoved && now - inp.twoAt < TWO_FINGER_TAP_MS) {
        const p = toFrame(inp.twoStart.x, inp.twoStart.y);
        sendIn('down', p, { b: 1 });
        sendIn('up', p, { b: 1 });
        flash(inp.twoStart.x, inp.twoStart.y);
      }
      inp.mode = left === 0 ? 'idle' : 'consumed';
      return;
    }
    if (left === 0) inp.mode = 'idle';
  }

  // ---------------------------------------------------------------- Apple Pencil (P3)
  // Sent as pen samples [x, y, pressure 0..1, tiltX, tiltY, twist]; the host injects a real Windows pen
  // (pressure/tilt/hover) or falls back to the mouse. Coalesced events keep the full 240 Hz pencil rate.
  const pen = { down: false, inRange: false, lastAt: -Infinity }; // -Infinity: no pencil seen yet
  const PALM_REJECT_MS = 600;
  function palmRejected() { return pen.down || performance.now() - pen.lastAt < PALM_REJECT_MS; }

  function penSample(e) {
    const p = toFrame(e.clientX, e.clientY);
    if (!p) return null;
    let tx = e.tiltX || 0, ty = e.tiltY || 0;
    if (!tx && !ty && typeof e.altitudeAngle === 'number' && e.altitudeAngle < Math.PI / 2) {
      // Safari reports altitude/azimuth; convert to tilt angles (Pointer Events spec formula).
      const t = Math.tan(e.altitudeAngle);
      tx = Math.atan(Math.cos(e.azimuthAngle) / t) * 180 / Math.PI;
      ty = Math.atan(Math.sin(e.azimuthAngle) / t) * 180 / Math.PI;
    }
    return [+p.x.toFixed(6), +p.y.toFixed(6), +(e.pressure || 0).toFixed(4), Math.round(tx), Math.round(ty), Math.round(e.twist || 0)];
  }
  function sendPen(e, events) {
    const pts = events.map(penSample).filter(Boolean);
    if (!pts.length) return;
    send({ t: 'pen', e, pts });
    state.stats.penSamples = (state.stats.penSamples || 0) + pts.length;
  }
  function coalesced(ev) {
    const list = typeof ev.getCoalescedEvents === 'function' ? ev.getCoalescedEvents() : [];
    return list && list.length ? list : [ev];
  }

  function onPen(ev) {
    pen.lastAt = performance.now();
    switch (ev.type) {
      case 'pointerdown':
        ev.preventDefault();
        try { canvas.setPointerCapture(ev.pointerId); } catch { }
        if (inp.mode === 'drag') endDrag();   // a finger drag in progress ends when the pencil lands
        cancelLongPress();
        inp.pointers.clear();
        inp.mode = 'idle';
        pen.down = true;
        pen.inRange = true;
        sendPen('down', [ev]);
        break;
      case 'pointermove':
        if (pen.down) sendPen('move', coalesced(ev));
        else { pen.inRange = true; sendPen('hover', coalesced(ev)); }
        break;
      case 'pointerup':
      case 'pointercancel':
        if (pen.down) { pen.down = false; sendPen('up', [ev]); }
        break;
      case 'pointerleave':
      case 'pointerout':
        if (pen.down) { pen.down = false; sendPen('up', [ev]); }
        if (pen.inRange) { pen.inRange = false; sendPen('leave', [ev]); }
        break;
    }
  }

  // Mouse (desktop browser, e.g. testing): pass through directly.
  function onMouse(ev) {
    const p = toFrame(ev.clientX, ev.clientY);
    const b = ev.button === 2 ? 1 : ev.button === 1 ? 2 : 0;
    if (ev.type === 'pointermove') sendIn('move', p);
    else if (ev.type === 'pointerdown') { ev.preventDefault(); sendIn('down', p, { b }); }
    else if (ev.type === 'pointerup') sendIn('up', p, { b });
  }

  function flash(x, y) {
    const d = document.createElement('div');
    d.className = 'touch-flash';
    d.style.left = `${x}px`;
    d.style.top = `${y}px`;
    document.body.appendChild(d);
    setTimeout(() => d.remove(), 450);
  }

  canvas.addEventListener('pointerdown', onPointerDown);
  canvas.addEventListener('pointermove', onPointerMove);
  canvas.addEventListener('pointerup', onPointerUp);
  canvas.addEventListener('pointercancel', onPointerUp);
  canvas.addEventListener('pointerleave', ev => { if (ev.pointerType === 'pen') onPen(ev); });
  canvas.addEventListener('contextmenu', e => e.preventDefault());
  canvas.addEventListener('wheel', ev => {
    ev.preventDefault();
    const p = toFrame(ev.clientX, ev.clientY);
    const k = ev.deltaMode === 1 ? 40 : 1; // lines -> px
    sendIn('wheel', p, { dy: Math.round(-ev.deltaY * k * WHEEL_PER_PX), dx: Math.round(ev.deltaX * k * WHEEL_PER_PX) });
  }, { passive: false });

  // HUD: three-finger tap (or "h" on a keyboard) toggles the stats overlay.
  document.addEventListener('touchstart', e => { if (e.touches.length === 3) toggleHud(); }, { passive: true });
  document.addEventListener('keydown', e => { if (e.key === 'h') toggleHud(); });
  function toggleHud() { state.hudOn = !state.hudOn; hud.classList.toggle('hidden', !state.hudOn); }
  document.addEventListener('gesturestart', e => e.preventDefault());

  // ---------------------------------------------------------------- stats
  setInterval(() => {
    const now = performance.now();
    const dt = (now - state.window.t) / 1000;
    state.rates.rxFps = state.window.rxFrames / dt;
    state.rates.mbps = state.window.rxBytes * 8 / dt / 1e6;
    state.rates.drawFps = state.window.drawn / dt;
    state.window = { t: now, rxFrames: 0, rxBytes: 0, drawn: 0 };
    if (state.hudOn) {
      const c = state.config;
      const f = state.shownFrame;
      hud.textContent = [
        `codec   ${c ? c.codec : '-'}  (${c ? c.encoder : '-'})  gen ${state.gen}`,
        `frame   ${f ? `${f.displayWidth}x${f.displayHeight}` : '-'}  canvas ${canvas.width}x${canvas.height}`,
        `rx      ${state.rates.rxFps.toFixed(1)} fps  ${state.rates.mbps.toFixed(1)} Mbit/s`,
        `draw    ${state.rates.drawFps.toFixed(1)} fps   rtt ${state.rtt.toFixed(1)} ms   display ${state.displayHz || '?'} Hz`,
        `timing  ${(() => { const t = perfSummary(state.perf); return `decode ${t.decodeMs}/${t.decodeMaxMs}  wait ${t.rafWaitMs}/${t.rafWaitMaxMs}  draw ${t.drawMs}/${t.drawMaxMs} ms (avg/max)`; })()}`,
        `decoder ${state.decoder ? state.decoder.state : 'none'} q=${state.decoder ? state.decoder.decodeQueueSize : 0} errors ${state.decoderErrors}`,
        `dropped ${state.stats.dropped}  coalesced ${state.stats.coalesced}  resyncs ${state.stats.resyncs}  reconnects ${state.stats.reconnects}`,
        `build   ${BUILD_ID}`,
      ].join('\n');
    }
  }, 1000);

  setInterval(() => {
    const f = state.shownFrame;
    const timing = perfSummary(state.perf);
    state.perf = newPerf();
    send({
      t: 'stats', rxFps: +state.rates.rxFps.toFixed(1), drawFps: +state.rates.drawFps.toFixed(1), mbps: +state.rates.mbps.toFixed(2),
      rtt: +state.rtt.toFixed(1), decodeQueue: state.decoder ? state.decoder.decodeQueueSize : -1,
      frame: f ? `${f.displayWidth}x${f.displayHeight}` : null, canvas: `${canvas.width}x${canvas.height}`,
      ...state.stats, decoderErrors: state.decoderErrors, ...timing,
    });
    // Surface slow rendering in the host log (at most once a minute) so it shows up in diagnostics.
    const now = performance.now();
    if ((timing.drawMs > 8 || timing.rafWaitMs > 20 || timing.decodeMs > 30) && now - state.lastSlowLog > 60000) {
      state.lastSlowLog = now;
      log('warn', `slow rendering: decode ${timing.decodeMs}/${timing.decodeMaxMs} ms, wait-for-frame ${timing.rafWaitMs}/${timing.rafWaitMaxMs} ms, ` +
        `draw ${timing.drawMs}/${timing.drawMaxMs} ms (avg/max); rx ${state.rates.rxFps.toFixed(0)} fps, drawn ${state.rates.drawFps.toFixed(0)} fps, ` +
        `frame ${f ? `${f.displayWidth}x${f.displayHeight}` : '-'} -> canvas ${canvas.width}x${canvas.height}`);
    }
  }, STATS_MS);

  // Exposed for automated tests and for debugging from a desktop browser console.
  window.__display = { state, get stats() { return { ...state.stats, gen: state.gen, codec: state.config && state.config.codec, rtt: state.rtt, decoderErrors: state.decoderErrors, hasPicture: state.hasPicture }; } };

  // ---------------------------------------------------------------- start
  async function start() {
    if (!window.isSecureContext) {
      setStatus('보안 연결이 아닙니다', 'https:// 주소로 접속해야 합니다.\nPC의 설정 페이지(http://PC주소:8080/setup)에서 인증서를 설치하세요.');
      log('error', 'not a secure context: ' + location.href);
      return;
    }
    if (!('VideoDecoder' in window)) {
      setStatus('이 브라우저는 WebCodecs를 지원하지 않습니다', 'iPadOS 16.4 이상의 Safari가 필요합니다.');
      log('error', 'VideoDecoder not available: ' + navigator.userAgent);
      return;
    }
    state.caps = await detectCaps();
    log('info', `client ${BUILD_ID} start; caps h264=${state.caps.h264} hevc=${state.caps.hevc}; standalone=${!!navigator.standalone}; dpr=${devicePixelRatio}; ${innerWidth}x${innerHeight}`);
    if (!state.caps.h264 && !state.caps.hevc) {
      setStatus('H.264/HEVC 디코딩을 사용할 수 없습니다', navigator.userAgent);
      return;
    }
    // In a Safari tab on the iPad (not the home-screen app): explain "Add to Home Screen" first. The tab and the app
    // keep separate storage, so connecting here would make the user allow this iPad twice on the PC.
    let inSafariOk = false;
    try { inSafariOk = localStorage.getItem('useInSafari') === '1'; } catch { }
    if (navigator.standalone === false && !inSafariOk) {
      log('info', 'Safari tab: showing the add-to-home-screen guide');
      setStatus('홈 화면에 추가하세요',
        '전체 화면 앱처럼 쓰려면 홈 화면에 추가합니다.\n\n' +
        '1. 주소창 오른쪽의 공유 버튼(□↑)을 누릅니다\n' +
        '2. 홈 화면에 추가 → 추가\n' +
        '3. 홈 화면의 iPad Display 아이콘으로 엽니다\n\n' +
        '처음 열 때 PC에 뜨는 창에서 허용을 누르세요.');
      statusEl.classList.add('guide');
      statusAction.textContent = 'Safari에서 그냥 쓰기';
      statusAction.onclick = e => {
        e.preventDefault();
        try { localStorage.setItem('useInSafari', '1'); } catch { }
        run();
      };
      return;
    }
    run();
  }

  function run() {
    sizeCanvas();
    keepAwake();
    connect('start');
    measureRefresh();
  }
  start();
})();
