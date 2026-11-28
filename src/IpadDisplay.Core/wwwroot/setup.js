'use strict';
(async () => {
  const $ = id => document.getElementById(id);
  let info = { httpsPort: 8443 };
  try { info = await (await fetch('/api/info', { cache: 'no-store' })).json(); } catch { }
  const url = `https://${location.hostname}:${info.httpsPort}/`;
  $('open').href = url;
  $('url').textContent = url;
  if (info.caFingerprint) $('fp').textContent = info.caFingerprint.match(/.{2}/g).join(':');
  if (info.addresses) $('addrs').textContent = info.addresses.map(a => `${a.ip} (${a.iface})`).join(', ') || '-';

  async function check() {
    const el = $('check');
    el.className = '';
    el.textContent = '확인 중…';
    try {
      const r = await fetch(`https://${location.hostname}:${info.httpsPort}/api/ping`, { cache: 'no-store', mode: 'cors' });
      if (!r.ok) throw new Error('HTTP ' + r.status);
      el.className = 'ok';
      el.textContent = '✓ 인증서가 신뢰됩니다. 4단계로 진행하세요.';
    } catch (e) {
      el.className = 'bad';
      el.textContent = '✗ 아직 HTTPS 연결이 신뢰되지 않습니다 (2·3단계를 확인하세요).';
    }
  }
  $('check-btn').addEventListener('click', check);
  if (location.protocol === 'https:') check();
})();
