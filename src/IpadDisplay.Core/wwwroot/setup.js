'use strict';
// First-time setup wizard (D3). Opened over plain HTTP from the QR code; checks on its own whether the iPad already
// trusts the local CA (an HTTPS request to the display port succeeds) and highlights the step the user is on.
(async () => {
  const $ = id => document.getElementById(id);
  let info = { httpsPort: 8443 };
  try { info = await (await fetch('/api/info', { cache: 'no-store' })).json(); } catch { }
  const url = `https://${location.hostname}:${info.httpsPort}/`;
  $('open').href = url;
  $('open-top').href = url;
  $('url').textContent = url;
  if (info.caFingerprint) $('fp').textContent = info.caFingerprint.match(/.{2}/g).join(':');
  if (info.addresses) $('addrs').textContent = info.addresses.map(a => `${a.ip} (${a.iface})`).join(', ') || '-';

  // iPadOS Safari reports itself as a Mac; touch points tell them apart. Other iOS browsers can't install profiles.
  const ua = navigator.userAgent;
  const isIpad = /iPad/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1);
  const otherBrowser = /CriOS|FxiOS|EdgiOS|OPiOS|DuckDuckGo|GSA\//.test(ua);
  if (isIpad && otherBrowser) {
    $('not-safari').classList.remove('hidden');
    $('this-url').textContent = location.href;
    $('copy-url').addEventListener('click', async () => {
      try { await navigator.clipboard.writeText(location.href); $('copy-url').textContent = '복사됨'; } catch { }
    });
  }
  if (!isIpad) $('not-ipad').classList.remove('hidden');

  // Step 1 cannot be detected from here; remember that the button was pressed.
  const downloaded = () => { try { return localStorage.getItem('caDownloaded') === '1'; } catch { return false; } };
  $('dl').addEventListener('click', () => { try { localStorage.setItem('caDownloaded', '1'); } catch { } setTimeout(render, 500); });

  let trusted = false;
  function render() {
    const steps = ['s1', 's2', 's3', 's4'];
    const current = trusted ? 's4' : downloaded() ? 's2' : 's1';
    const idx = steps.indexOf(current);
    steps.forEach((s, i) => {
      $(s).classList.toggle('ok', i < idx);
      $(s).classList.toggle('current', i === idx);
    });
    // Steps 2 and 3 are both done in the Settings app; highlight them together.
    if (current === 's2') $('s3').classList.add('current');
    $('all-done').classList.toggle('hidden', !trusted);
  }

  let checking = false;
  async function check() {
    if (checking) return;
    checking = true;
    const el = $('check');
    try {
      const r = await fetch(`https://${location.hostname}:${info.httpsPort}/api/ping`, { cache: 'no-store', mode: 'cors' });
      if (!r.ok) throw new Error('HTTP ' + r.status);
      trusted = true;
      el.className = 'ok';
      el.textContent = '✓ 인증서가 설치되고 신뢰되었습니다.';
    } catch {
      trusted = false;
      el.className = 'bad';
      el.textContent = downloaded()
        ? '아직 신뢰되지 않았습니다. 설정 앱에서 2·3단계를 마치고 돌아오세요 (자동으로 다시 확인합니다).'
        : '아직 인증서가 없습니다. 1단계부터 시작하세요.';
    } finally {
      checking = false;
      render();
    }
  }
  $('check-btn').addEventListener('click', check);
  // Re-check when the user comes back from the Settings app, and every few seconds while the page is visible.
  document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') check(); });
  window.addEventListener('pageshow', check);
  setInterval(() => { if (document.visibilityState === 'visible' && !trusted) check(); }, 3000);
  render();
  check();
})();
