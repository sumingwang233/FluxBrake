const PX = window.FB_PX || '';
const fmt = b => {
  if (!b || b <= 0) return '0 B';
  const u = ['B', 'KB', 'MB', 'GB', 'TB'];
  let i = 0, v = b;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return (i > 0 ? v.toFixed(1) : v) + ' ' + u[i];
};
async function ctl(action) {
  await fetch(PX + '/api/v1/control/' + action, { method: 'POST' });
  refresh();
}
async function scanFolder() {
  const folder = document.getElementById('scanDir').value.trim();
  if (!folder) return;
  const r = await fetch(PX + '/api/v1/scan', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ folder })
  });
  const j = await r.json();
  document.getElementById('scanMsg').textContent = j.ok ? ('新增 ' + j.added + ' 个视频') : ('扫描失败：' + (j.error || ''));
  refresh();
}
async function saveCfg() {
  const outputDir = document.getElementById('outDir').value.trim();
  const minFreeDiskGb = parseFloat(document.getElementById('minDisk').value) || 2.0;
  await fetch(PX + '/api/v1/config', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ outputDir, minFreeDiskGb })
  });
  document.getElementById('scanMsg').textContent = '设置已保存';
}
async function loadCfgOnce() {
  try {
    const c = await (await fetch(PX + '/api/v1/config')).json();
    if (c.outputDir) document.getElementById('outDir').value = c.outputDir;
    if (c.minFreeDiskGb) document.getElementById('minDisk').value = c.minFreeDiskGb;
    if (Array.isArray(c.accessibleRoots) && c.accessibleRoots.length && !document.getElementById('scanDir').value) {
      document.getElementById('scanDir').value = c.accessibleRoots[0];
    }
  } catch (e) {}
}
async function refresh() {
  try {
    const [s, q, l] = await Promise.all([
      fetch(PX + '/api/v1/status').then(r => r.json()),
      fetch(PX + '/api/v1/queue').then(r => r.json()),
      fetch(PX + '/api/v1/logs?tail=80').then(r => r.json())
    ]);
    document.getElementById('encBadge').textContent = s.gpuBanner || 'fnOS';
    const dEl = document.getElementById('diskBadge');
    dEl.textContent = '磁盘余 ' + (s.diskFreeGb || 0).toFixed(1) + ' GB';
    dEl.className = 'pill ' + (s.diskFreeGb < s.diskThresholdGb ? 'err' : 'ok');
    document.getElementById('statusText').textContent = s.statusText || '';
    document.getElementById('overallBar').style.width = (s.overallPercent || 0) + '%';
    document.getElementById('overallCounts').textContent = `${s.finished}/${s.total} · 成功 ${s.ok} · 跳过 ${s.skipped} · 失败 ${s.failed}`;
    const sz = document.getElementById('sizeSummary');
    if (s.totalInputBytes > 0) {
      sz.style.display = 'block';
      sz.style.color = s.sizeIsSmaller ? '#34d399' : '#fbbf24';
      sz.textContent = `总体积 ${fmt(s.totalInputBytes)} → ${fmt(s.totalOutputBytes)} (${s.sizeDeltaPercent.toFixed(1)}%)`;
    } else {
      sz.style.display = 'none';
    }
    const esc = t => String(t || '').replace(/[&<>"]/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]));
    document.getElementById('queueBody').innerHTML = q.slice(0, 120).map(i =>
      `<tr><td class="${i.state === 'Failed' ? 'failed' : ''}" title="${esc(i.errorMessage)}">${esc(i.fileName)}</td><td>${esc(i.status)}</td><td>${(i.progress || 0).toFixed(0)}%</td><td>${esc(i.speedInfo)}</td><td>${esc(i.sizeDeltaBadge)}</td></tr>`
    ).join('');
    document.getElementById('logsBox').textContent = (l.lines || []).join('\n') || '暂无日志';
  } catch (e) {
    document.getElementById('statusText').textContent = '连接断开';
  }
}
loadCfgOnce();
refresh();
setInterval(refresh, 1500);
