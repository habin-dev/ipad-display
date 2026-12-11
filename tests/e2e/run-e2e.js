// End-to-end test: DevServer (real ffmpeg + host runtime) -> WebSocket -> headless Chromium WebCodecs.
// Covers streaming, ffmpeg crash recovery, forced restart, host restart + client auto-reconnect,
// late join on a sparse (mostly static) stream, decoder error recovery and HEVC -> H.264 fallback.
//
// Usage: node tests/e2e/run-e2e.js   (after `dotnet build`; needs ffmpeg with libx264/libx265 and Playwright)
'use strict';

const { spawn } = require('child_process');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { chromium } = require('playwright');

const root = path.resolve(__dirname, '..', '..');
const dll = path.join(root, 'tools', 'IpadDisplay.DevServer', 'bin', 'Debug', 'net8.0', 'IpadDisplay.DevServer.dll');
const dataDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ipad-display-e2e-'));
const HTTP = 18180, HTTPS = 18543;
const base = `https://127.0.0.1:${HTTPS}`;
const lockFile = path.join(dataDir, 'locked'); // exists = DevServer simulates the Windows lock screen
const inputLog = path.join(dataDir, 'input.log'); // DevServer records injected mouse input here

let server = null;
let failures = 0;

function startServer(extra = []) {
  const p = spawn('dotnet', [dll, '--data', dataDir, '--http', String(HTTP), '--https', String(HTTPS), '--idle', '5', '--lock-file', lockFile, ...extra], { stdio: ['ignore', 'pipe', 'pipe'] });
  const logFile = fs.createWriteStream(path.join(dataDir, 'server-stdout.log'), { flags: 'a' });
  p.stdout.pipe(logFile);
  p.stderr.pipe(logFile);
  server = p;
  return p;
}

async function stopServer() {
  if (!server) return;
  const p = server;
  server = null;
  p.kill('SIGTERM');
  await new Promise(r => { p.once('exit', r); setTimeout(() => { try { p.kill('SIGKILL'); } catch { } r(); }, 5000); });
}

async function waitFor(desc, fn, timeoutMs = 15000, intervalMs = 200) {
  const t0 = Date.now();
  let last;
  while (Date.now() - t0 < timeoutMs) {
    try { last = await fn(); if (last) return last; } catch (e) { last = e; }
    await new Promise(r => setTimeout(r, intervalMs));
  }
  throw new Error(`timeout waiting for ${desc} (last: ${last instanceof Error ? last.message : JSON.stringify(last)})`);
}

async function status() {
  const r = await fetch(`http://127.0.0.1:${HTTP}/api/status`);
  return r.json();
}

async function step(name, fn) {
  const t0 = Date.now();
  try {
    await fn();
    console.log(`  PASS  ${name} (${Date.now() - t0} ms)`);
  } catch (e) {
    failures++;
    console.log(`  FAIL  ${name}: ${e.message}`);
  }
}

const stats = page => page.evaluate(() => window.__display && window.__display.stats);

async function main() {
  if (!fs.existsSync(dll)) throw new Error(`DevServer not built: ${dll}`);
  console.log(`data dir: ${dataDir}`);
  startServer();
  await waitFor('server up', async () => (await fetch(`http://127.0.0.1:${HTTP}/api/ping`)).ok);

  const browser = await chromium.launch();
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 }, deviceScaleFactor: 2 });
  const page = await context.newPage();

  // Preflight: the test browser itself must decode H.264 via WebCodecs, otherwise every test below
  // would just time out. (Some Chromium headless-shell builds ship without proprietary codecs.)
  await page.goto(`http://127.0.0.1:${HTTP}/api/ping`);
  const support = await page.evaluate(async () => {
    if (!('VideoDecoder' in window)) return 'no VideoDecoder';
    const r = await VideoDecoder.isConfigSupported({ codec: 'avc1.640029' });
    return r.supported ? 'ok' : 'avc1 unsupported';
  }).catch(e => 'error: ' + e.message);
  console.log(`browser: Chromium ${browser.version()}, H.264 WebCodecs: ${support}`);
  if (support !== 'ok') throw new Error(`test browser cannot decode H.264 (${support}); use a Playwright build with proprietary codecs`);

  const consoleLines = [];
  page.on('console', m => consoleLines.push(m.text()));

  await step('setup page over HTTP links to HTTPS and serves CA', async () => {
    const p2 = await context.newPage();
    await p2.goto(`http://127.0.0.1:${HTTP}/`);
    await waitFor('setup link', async () => (await p2.getAttribute('#open', 'href')) === `https://127.0.0.1:${HTTPS}/`);
    const ca = await fetch(`http://127.0.0.1:${HTTP}/ca.crt`);
    if (ca.headers.get('content-type') !== 'application/x-x509-ca-cert') throw new Error('bad CA content type');
    await p2.close();
  });

  await step('streams and decodes H.264', async () => {
    await page.goto(base + '/');
    const s = await waitFor('decoded frames', async () => { const s = await stats(page); return s && s.decoded >= 30 && s; });
    if (!s.codec.startsWith('avc1')) throw new Error('unexpected codec ' + s.codec);
    if (!s.hasPicture) throw new Error('no picture');
    // Steady state: almost every received frame is decoded (no overload/resync loops).
    const a = await stats(page);
    await new Promise(r => setTimeout(r, 3000));
    const b = await stats(page);
    const rx = b.rxFrames - a.rxFrames, dec = b.decoded - a.decoded;
    console.log(`        (3 s steady state: received ${rx}, decoded ${dec}, dropped ${b.dropped - a.dropped}, resyncs ${b.resyncs - a.resyncs})`);
    if (rx < 60 || dec < rx * 0.9) throw new Error(`decoded ${dec} of ${rx}`);
    // Render timing instrumentation is collected (shown in the HUD and sent with stats).
    const perf = await page.evaluate(() => { const p = window.__display.state.perf; return { decN: p.decN, drawN: p.drawN, draw: p.drawSum / Math.max(1, p.drawN), dec: p.decSum / Math.max(1, p.decN) }; });
    console.log(`        (timing: decode ${perf.dec.toFixed(1)} ms, draw ${perf.draw.toFixed(1)} ms avg over ${perf.drawN} frames)`);
    if (perf.decN === 0 || perf.drawN === 0) throw new Error('no render timing collected');
  });

  await step('recovers after ffmpeg is killed', async () => {
    const st = await status();
    const before = await stats(page);
    process.kill(st.pipeline.pid, 'SIGKILL');
    await waitFor('new generation decoding', async () => {
      const s = await stats(page);
      return s.gen > before.gen && s.decoded > before.decoded + 30;
    }, 20000);
  });

  await step('restart on request (e.g. display change)', async () => {
    const before = await stats(page);
    const r = await fetch(`http://127.0.0.1:${HTTP}/api/restart`, { method: 'POST', headers: { 'X-Ipad-Display': '1' } });
    if (!r.ok) throw new Error('restart endpoint ' + r.status);
    await waitFor('new generation', async () => { const s = await stats(page); return s.gen > before.gen && s.decoded > before.decoded + 20; }, 20000);
  });

  await step('lock screen: waits without blaming encoders, resumes on unlock', async () => {
    const before = await stats(page);
    const st0 = await status();
    fs.writeFileSync(lockFile, '');                       // "lock" the desktop
    process.kill(st0.pipeline.pid, 'SIGKILL');            // capture dies, like ddagrab on the secure desktop
    await waitFor('CaptureBlocked state', async () => (await status()).pipeline.state === 'CaptureBlocked', 10000);
    await new Promise(r => setTimeout(r, 4000));          // stay locked for a while
    const st1 = await status();
    if (st1.pipeline.state !== 'CaptureBlocked') throw new Error('left CaptureBlocked while locked: ' + st1.pipeline.state);
    const failed = st1.encoderProbes.filter(p => !p.ok);
    if (failed.length) throw new Error('encoders blamed for the lock screen: ' + failed.map(f => f.id).join(', '));
    if ((await stats(page)).reconnects !== before.reconnects) throw new Error('client reconnected while locked');
    fs.unlinkSync(lockFile);                              // "unlock": the Windows host gets a SessionUnlock event
    const t0 = Date.now();
    await fetch(`http://127.0.0.1:${HTTP}/api/restart`, { method: 'POST', headers: { 'X-Ipad-Display': '1' } });
    await waitFor('streaming again', async () => { const s = await stats(page); return s.gen > before.gen && s.decoded > before.decoded + 10; }, 10000);
    const after = await stats(page);
    console.log(`        (picture back ${Date.now() - t0} ms after unlock; codec ${before.codec} -> ${after.codec})`);
    if (after.codec !== before.codec) throw new Error('codec changed across lock: ' + after.codec);
  });

  await step('decoder error -> rebuild + resync', async () => {
    const before = await stats(page);
    await page.evaluate(() => {
      const st = window.__display.state;
      // Garbage delta frame -> the decoder errors out; the client must rebuild it and ask for a resync.
      st.decoder.decode(new EncodedVideoChunk({ type: 'key', timestamp: 0, data: new Uint8Array([0, 0, 0, 2, 0x65, 0xff]) }));
    });
    await waitFor('decoding again', async () => { const s = await stats(page); return s.decoded > before.decoded + 30; }, 15000);
    const after = await stats(page);
    console.log(`        (decoderErrors ${before.decoderErrors} -> ${after.decoderErrors}, resyncs ${after.resyncs})`);
  });

  await step('host restart -> client reconnects by itself', async () => {
    const before = await stats(page);
    await stopServer();
    await waitFor('client notices', async () => (await stats(page)).reconnects > before.reconnects, 15000);
    startServer();
    await waitFor('decoding after reconnect', async () => { const s = await stats(page); return s.decoded > before.decoded + 30; }, 30000);
  });
  await page.close();
  await stopServer();

  // Sparse stream: one frame every 2 s (like a static desktop with dup_frames=0). A second client that joins
  // between frames must get a picture immediately from the cached GOP, not wait for the next frame.
  startServer(['--pattern', 'sparse']);
  await waitFor('server up', async () => (await fetch(`http://127.0.0.1:${HTTP}/api/ping`)).ok);
  await step('late join on sparse stream gets picture from GOP cache', async () => {
    const a = await context.newPage();
    await a.goto(base + '/');
    await waitFor('first client picture', async () => (await stats(a))?.hasPicture, 20000);
    await new Promise(r => setTimeout(r, 900));
    const b = await context.newPage();
    const t0 = Date.now();
    await b.goto(base + '/');
    await waitFor('second client picture', async () => (await stats(b))?.hasPicture, 5000, 50);
    const ms = Date.now() - t0;
    console.log(`        (second client had a picture after ${ms} ms; source emits a frame every 2000 ms)`);
    if (ms > 1500) throw new Error(`took ${ms} ms`);
    await a.close();
    await b.close();
  });
  await stopServer();

  // Client claims HEVC support but cannot actually decode it -> must fall back to H.264 automatically.
  startServer();
  await waitFor('server up', async () => (await fetch(`http://127.0.0.1:${HTTP}/api/ping`)).ok);
  await step('HEVC failure falls back to H.264', async () => {
    const ctx2 = await browser.newContext({ ignoreHTTPSErrors: true });
    await ctx2.addInitScript(() => {
      const orig = VideoDecoder.isConfigSupported.bind(VideoDecoder);
      VideoDecoder.isConfigSupported = async cfg => (cfg.codec.startsWith('hvc1') ? { supported: true, config: cfg } : orig(cfg));
    });
    const p = await ctx2.newPage();
    await p.goto(base + '/');
    const s = await waitFor('decoding after fallback', async () => { const s = await stats(p); return s && s.decoded > 20 && s; }, 40000);
    if (!s.codec.startsWith('avc1')) throw new Error('still on ' + s.codec);
    const hevcBroken = await p.evaluate(() => localStorage.getItem('hevcBroken'));
    if (hevcBroken !== '1') throw new Error('hevcBroken not remembered');
    const logs = fs.readdirSync(path.join(dataDir, 'logs')).map(f => fs.readFileSync(path.join(dataDir, 'logs', f), 'utf8')).join('\n');
    if (!/Stream generation \d+: hvc1\.[^ ]+ via libx265/.test(logs)) throw new Error('HEVC stream was never started');
    await ctx2.close();
  });

  // P1: the host picks the virtual display and switches it to the iPad's resolution, following rotation.
  await stopServer();
  startServer(['--fake-displays', '--input-log', inputLog]);
  await waitFor('server up', async () => (await fetch(`http://127.0.0.1:${HTTP}/api/ping`)).ok);
  await step('virtual display follows iPad resolution and rotation', async () => {
    const ctx3 = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 }, deviceScaleFactor: 2 });
    const p = await ctx3.newPage();
    await p.goto(base + '/');
    await waitFor('decoding', async () => (await stats(p))?.decoded > 5, 20000);
    const landscape = await waitFor('virtual display at 2048x1536', async () => {
      const d = (await status()).display;
      return d.selected && d.selected.startsWith('DISPLAY2 2048x1536') && d;
    }, 10000);
    if (landscape.ipadResolution !== '2048x1536') throw new Error('ipadResolution ' + landscape.ipadResolution);
    if (landscape.resolutionWarning) throw new Error('unexpected warning: ' + landscape.resolutionWarning);
    await p.setViewportSize({ width: 768, height: 1024 });   // rotate to portrait
    await waitFor('virtual display at 1536x2048', async () => (await status()).display.ipadResolution === '1536x2048', 10000);
    const logs = fs.readdirSync(path.join(dataDir, 'logs')).map(f => fs.readFileSync(path.join(dataDir, 'logs', f), 'utf8')).join('\n');
    if (!/Switched DISPLAY2 from 1920x1080@60Hz to 2048x1536@60Hz/.test(logs)) throw new Error('no landscape switch in log');
    if (!/Switched DISPLAY2 from 2048x1536@60Hz to 1536x2048@60Hz/.test(logs)) throw new Error('no portrait switch in log');
    console.log('        (DISPLAY2 1920x1080 -> 2048x1536 (landscape) -> 1536x2048 (portrait))');
    await ctx3.close();
  });

  // P2: touch gestures become mouse input on the captured (fake) virtual display at x=1920.
  await step('touch gestures -> mouse input on the virtual display', async () => {
    const ctx4 = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 }, deviceScaleFactor: 2, hasTouch: true });
    const p = await ctx4.newPage();
    await p.goto(base + '/');
    await waitFor('decoding', async () => (await stats(p))?.decoded > 5, 20000);
    await waitFor('virtual display at 2048x1536', async () => ((await status()).display.selected || '').startsWith('DISPLAY2 2048x1536'), 10000);
    // Test pattern is 1280x720, drawn into a 2048x1536 canvas: 2048x1152 at y=192. Desktop rect: x 1920, 2048x1536.
    const cdp = await ctx4.newCDPSession(p);
    const touch = (type, pts) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: pts.map(([x, y], i) => ({ x, y, id: i + 1 })) });
    const lines = () => (fs.existsSync(inputLog) ? fs.readFileSync(inputLog, 'utf8').trim().split('\n').filter(Boolean) : []);
    const reset = () => fs.writeFileSync(inputLog, '');
    const settle = () => new Promise(r => setTimeout(r, 400));

    reset();
    await touch('touchStart', [[512, 384]]); await touch('touchEnd', []); await settle();
    let l = lines();
    if (!(l.includes('move 2944 768') && l.indexOf('button Left down') >= 0 && l.indexOf('button Left up') > l.indexOf('button Left down')))
      throw new Error('tap -> left click at 2944,768 expected, got: ' + l.join(' | '));

    reset();
    await touch('touchStart', [[256, 288]]); await new Promise(r => setTimeout(r, 800)); await touch('touchEnd', []); await settle();
    l = lines();
    if (!(l.includes('move 2432 512') && l.includes('button Right down') && l.includes('button Right up') && !l.some(x => x.startsWith('button Left'))))
      throw new Error('long press -> right click at 2432,512 expected, got: ' + l.join(' | '));

    reset();
    await touch('touchStart', [[300, 300]]);
    for (let i = 1; i <= 10; i++) await touch('touchMove', [[300 + i * 10, 300 + i * 5]]);
    await touch('touchEnd', []); await settle();
    l = lines();
    const down = l.indexOf('button Left down'), up = l.lastIndexOf('button Left up');
    if (!(down >= 0 && up > down && l.slice(down, up).filter(x => x.startsWith('move')).length >= 5))
      throw new Error('drag -> left down, moves, left up expected, got: ' + l.join(' | '));

    reset();
    await touch('touchStart', [[400, 500], [600, 500]]);
    for (let i = 1; i <= 10; i++) await touch('touchMove', [[400, 500 - i * 10], [600, 500 - i * 10]]); // fingers up 100 px
    await touch('touchEnd', []); await settle();
    l = lines();
    const wheel = l.filter(x => x.startsWith('wheel')).map(x => +x.split(' ')[1]).reduce((a, b) => a + b, 0);
    if (!(wheel <= -250 && wheel >= -350) || l.some(x => x.startsWith('button')))
      throw new Error(`two-finger scroll up 100px -> wheel about -300 and no clicks expected, got ${wheel}: ` + l.join(' | '));

    // Disconnect in the middle of a drag: the host must release the button.
    reset();
    await touch('touchStart', [[300, 300]]);
    for (let i = 1; i <= 4; i++) await touch('touchMove', [[300 + i * 15, 300]]);
    await waitFor('drag started', async () => lines().includes('button Left down'), 3000, 50);
    await ctx4.close();
    await waitFor('left button released after disconnect', async () => lines().includes('button Left up'), 20000);
    console.log(`        (tap, long press, drag, two-finger scroll (wheel ${wheel}), release on disconnect)`);
  });

  // P3: a pen pointer (pressure + tilt) becomes Windows pen input; hover before contact; palm rejection.
  await step('Apple Pencil -> pen with pressure, tilt and hover', async () => {
    const ctx5 = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 }, deviceScaleFactor: 2, hasTouch: true });
    const p = await ctx5.newPage();
    await p.goto(base + '/');
    await waitFor('decoding', async () => (await stats(p))?.decoded > 5, 20000);
    await waitFor('virtual display at 2048x1536', async () => ((await status()).display.selected || '').startsWith('DISPLAY2 2048x1536'), 10000);
    const cdp = await ctx5.newCDPSession(p);
    const penEv = (type, x, y, extra = {}) => cdp.send('Input.dispatchMouseEvent', { type, x, y, pointerType: 'pen', ...extra });
    const lines = () => (fs.existsSync(inputLog) ? fs.readFileSync(inputLog, 'utf8').trim().split('\n').filter(Boolean) : []);
    fs.writeFileSync(inputLog, '');

    await penEv('mouseMoved', 512, 384);                                                   // hover
    await penEv('mousePressed', 512, 384, { button: 'left', buttons: 1, clickCount: 1, force: 0.5, tiltX: 30, tiltY: -20 });
    for (let i = 1; i <= 5; i++) await penEv('mouseMoved', 512 + i * 10, 384, { button: 'left', buttons: 1, force: 0.5 + i * 0.1, tiltX: 30, tiltY: -20 });
    // Palm: a finger touching while the pencil is down must be ignored.
    const touch = (type, pts) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: pts.map(([x, y], i) => ({ x, y, id: i + 1 })) });
    await touch('touchStart', [[100, 600]]); await touch('touchEnd', []);
    await penEv('mouseReleased', 562, 384, { button: 'left', buttons: 0, clickCount: 1 });
    await new Promise(r => setTimeout(r, 500));
    const l = lines();
    const idx = k => l.findIndex(x => x.startsWith('pen ' + k));
    if (!(idx('Hover') >= 0 && idx('Down') > idx('Hover') && idx('Up') > idx('Down')))
      throw new Error('expected pen Hover, Down, Move..., Up: ' + l.join(' | '));
    const down = l[idx('Down')];
    if (!/^pen Down 2944 768 p512 t30,-20$/.test(down)) throw new Error('down sample wrong: ' + down);
    const pressures = l.filter(x => x.startsWith('pen Move')).map(x => +x.match(/ p(\d+)/)[1]);
    if (!(pressures.length >= 4 && pressures[pressures.length - 1] > pressures[0])) throw new Error('pressure should rise: ' + pressures);
    if (l.some(x => x.startsWith('button'))) throw new Error('palm/finger produced a mouse click while the pencil was down: ' + l.join(' | '));
    console.log(`        (hover -> down p512 tilt 30/-20 -> pressure ${pressures.join(',')} -> up; palm ignored)`);
    await ctx5.close();
  });

  // The virtual display exists only while an iPad is connected.
  await stopServer();
  startServer(['--fake-displays', '--virtual-off', '1']);
  await waitFor('server up', async () => (await fetch(`http://127.0.0.1:${HTTP}/api/ping`)).ok);
  await step('virtual display attached while iPad connected, detached after it leaves', async () => {
    await waitFor('detached with no iPad', async () => (await status()).display.virtualAttached === false, 10000);
    const ctx6 = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 }, deviceScaleFactor: 2 });
    const p = await ctx6.newPage();
    const t0 = Date.now();
    await p.goto(base + '/');
    await waitFor('attached in iPad resolution', async () => {
      const d = (await status()).display;
      return d.virtualAttached === true && (d.selected || '').startsWith('DISPLAY2 2048x1536');
    }, 10000);
    const attachMs = Date.now() - t0;
    await waitFor('decoding', async () => (await stats(p))?.decoded > 5, 20000);
    const t1 = Date.now();
    await ctx6.close();                                       // app closed
    await waitFor('detached again', async () => (await status()).display.virtualAttached === false, 10000);
    const detachMs = Date.now() - t1;
    const logs = fs.readdirSync(path.join(dataDir, 'logs')).map(f => fs.readFileSync(path.join(dataDir, 'logs', f), 'utf8')).join('\n');
    if (!/iPad connected: attached virtual display DISPLAY2 at 1920,0 as 2048x1536@60Hz/.test(logs) && !/attached virtual display DISPLAY2 at -?\d+,-?\d+ as 2048x1536@60Hz/.test(logs))
      throw new Error('no attach line in host log');
    if (!/Detached virtual display DISPLAY2 \(no iPad for 1 s\)/.test(logs)) throw new Error('no detach line in host log');
    console.log(`        (attached ${attachMs} ms after opening, detached ${detachMs} ms after closing with a 1 s grace)`);
  });

  await step('client logs reach the host log', async () => {
    const logs = fs.readdirSync(path.join(dataDir, 'logs')).map(f => fs.readFileSync(path.join(dataDir, 'logs', f), 'utf8')).join('\n');
    if (!/\[Client [^\]]+\] .*client [0-9a-f]+ start; caps/.test(logs)) throw new Error('no client start line in host log');
    if (!/\[Client c\d+\] .*config gen=/.test(logs)) throw new Error('no client config line (WebSocket log path) in host log');
    if (!/\[Client c\d+\] stats .*"drawMs":/.test(logs)) throw new Error('client stats in host log lack render timing');
    if (!/display refresh ~\d+ Hz/.test(logs)) throw new Error('client did not report its display refresh rate');
  });

  // D3: setup wizard and the Safari-tab guide.
  // A private address of this machine (the host only serves LAN addresses), to see the progress the way the PC would.
  const lanIp = Object.values(os.networkInterfaces()).flat()
    .find(a => a && a.family === 'IPv4' && !a.internal && /^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|169\.254\.)/.test(a.address))?.address;
  await step('setup wizard detects the trusted certificate (and the PC sees the progress)', async () => {
    const ctx8 = await browser.newContext({ ignoreHTTPSErrors: true });
    const p8 = await ctx8.newPage();
    const host = lanIp || '127.0.0.1';
    await p8.goto(`http://${host}:${HTTP}/setup`);
    await waitFor('trusted', async () => (await p8.textContent('#check')).includes('신뢰되었습니다'));
    if (await p8.isHidden('#all-done')) throw new Error('done card not shown');
    if (!(await p8.getAttribute('#s4', 'class')).includes('current')) throw new Error('step 4 not current');
    if (!(await p8.getAttribute('#s1', 'class')).includes('ok')) throw new Error('step 1 not marked done');
    if (lanIp) {
      const st = await waitFor('setup progress on the PC', async () => { const s = (await status()).setup; return s.step === 'CertificateTrusted' && s; });
      if (st.address !== lanIp) throw new Error('progress address ' + st.address);
      console.log(`        (PC saw ${st.step} from ${st.address})`);
    } else console.log('        (no LAN address: PC-side progress not checked)');
    await ctx8.close();
  });

  await step('Safari tab shows the add-to-home-screen guide instead of connecting', async () => {
    const ctx9 = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 } });
    await ctx9.addInitScript(() => Object.defineProperty(navigator, 'standalone', { value: false }));
    const p9 = await ctx9.newPage();
    await p9.goto(base + '/');
    await waitFor('guide', async () => (await p9.textContent('#status-title')).includes('홈 화면에 추가'));
    await new Promise(r => setTimeout(r, 1000));
    if ((await stats(p9)).decoded !== 0) throw new Error('connected although the guide is shown');
    await p9.click('#status-action');                        // "use it in Safari anyway"
    await waitFor('decoded after choosing Safari', async () => (await stats(p9)).decoded >= 10);
    await p9.reload();                                        // the choice is remembered
    await waitFor('decoded after reload', async () => { const s = await stats(p9); return s && s.decoded >= 10; });
    await ctx9.close();
  });

  // D1: device approval. A new iPad gets nothing (no video, no virtual display) until it is allowed on the PC.
  await stopServer();
  startServer(['--pairing', '--fake-displays', '--virtual-off', '1']);
  await waitFor('server up (pairing)', async () => (await fetch(`http://127.0.0.1:${HTTP}/api/ping`)).ok);
  const pairing = async () => (await fetch(`http://127.0.0.1:${HTTP}/api/pairing`)).json();
  const pairCmd = (what, id, headers = { 'X-Ipad-Display': '1' }) =>
    fetch(`http://127.0.0.1:${HTTP}/api/pairing/${what}?id=${id}`, { method: 'POST', headers });
  const statusText = p => p.evaluate(() => document.getElementById('status-title').textContent + ' | ' + document.getElementById('status-code').textContent);

  await step('device approval: unknown iPad waits, approve streams, remembered, revoke and deny', async () => {
    const ctx7 = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1024, height: 768 }, deviceScaleFactor: 2, hasTouch: true });
    const p7 = await ctx7.newPage();
    await p7.goto(base + '/');
    const req = await waitFor('pending request', async () => { const s = await pairing(); return s.pending.length === 1 && s.pending[0]; });
    await waitFor('code on the iPad', async () => (await statusText(p7)).endsWith(req.code));
    if (!/^\d{3} \d{3}$/.test(req.code)) throw new Error('bad code ' + req.code);
    await new Promise(r => setTimeout(r, 1500));
    if ((await stats(p7)).decoded !== 0) throw new Error('video reached an unapproved iPad');
    if ((await status()).display.virtualAttached) throw new Error('virtual display attached for an unapproved iPad');
    if ((await pairCmd('approve', req.id, {})).status !== 403) throw new Error('approve without the local header was accepted');

    if (!(await pairCmd('approve', req.id)).ok) throw new Error('approve failed');
    await waitFor('decoded after approval', async () => (await stats(p7)).decoded >= 10);
    const s1 = await pairing();
    if (s1.devices.length !== 1 || s1.pending.length !== 0) throw new Error('device not stored: ' + JSON.stringify(s1));

    await p7.reload();                                        // remembered: no new request
    await waitFor('decoded after reload', async () => { const s = await stats(p7); return s && s.decoded >= 10; });
    if ((await pairing()).pending.length !== 0) throw new Error('approved iPad was asked again');

    if (!(await pairCmd('revoke', req.id)).ok) throw new Error('revoke failed');
    await waitFor('revoked message', async () => (await statusText(p7)).includes('해제'));
    await new Promise(r => setTimeout(r, 1500));
    if ((await pairing()).pending.length !== 0) throw new Error('client retried on its own after revoke');

    await p7.touchscreen.tap(500, 400);                       // tap = ask again
    const req2 = await waitFor('second request', async () => { const s = await pairing(); return s.pending.length === 1 && s.pending[0]; });
    if (!(await pairCmd('deny', req2.id)).ok) throw new Error('deny failed');
    await waitFor('denied message', async () => (await statusText(p7)).includes('거부'));
    if ((await stats(p7)).hasPicture) throw new Error('picture still shown after deny');
    await ctx7.close();
  });

  await browser.close();
  await stopServer();
  console.log(failures ? `\n${failures} test(s) FAILED. Logs: ${dataDir}/logs` : `\nall e2e tests passed. Logs: ${dataDir}/logs`);
  process.exit(failures ? 1 : 0);
}

main().catch(async e => {
  console.error(e);
  await stopServer();
  process.exit(2);
});
