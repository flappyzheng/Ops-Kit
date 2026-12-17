using System;
using System.Text;
using System.Text.Json;

namespace OpsKit.AspNetCore
{
    /// <summary>管理端单页面板（内嵌 HTML，无外部静态资源）。</summary>
    internal static class OpsKitAdminPage
    {
        public static string Render(OpsKitOptions options, OpsKitAdminRegistry registry, string adminPath)
        {
            var title = string.IsNullOrWhiteSpace(options.Title) ? "OpsKit Admin" : options.Title!;
            var basePath = adminPath == "/" ? "" : adminPath.TrimEnd('/');
            var routesJson = OpsJson.Serialize(registry.Routes);

            return Template
                .Replace("__TITLE__", HtmlEncode(title))
                .Replace("__BASE__", HtmlEncode(basePath))
                .Replace("__ROUTES__", routesJson.Replace("</", "<\\/"));
        }

        static string HtmlEncode(string text)
        {
            return (text ?? string.Empty).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
        }

        const string Template = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>__TITLE__</title>
<style>
  * { box-sizing: border-box; }
  body { margin: 0; font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft YaHei", sans-serif; background: #f4f6f9; color: #1f2933; font-size: 13px; }
  header { background: #1f2937; color: #fff; padding: 10px 18px; display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
  header h1 { margin: 0; font-size: 16px; font-weight: 600; }
  header .badge { background: #374151; padding: 2px 9px; border-radius: 10px; font-size: 12px; }
  header .badge.running { background: #166534; }
  header .badge.draining { background: #92400e; }
  header .badge.stopping, header .badge.stopped { background: #991b1b; }
  header .spacer { flex: 1; }
  header label { font-size: 12px; cursor: pointer; user-select: none; }
  header button { background: #3b82f6; color: #fff; border: 0; border-radius: 4px; padding: 5px 12px; cursor: pointer; font-size: 12px; }
  .stats { display: grid; grid-template-columns: repeat(auto-fit, minmax(140px, 1fr)); gap: 10px; padding: 12px 18px 4px; }
  .stat { background: #fff; border-radius: 6px; padding: 10px 12px; box-shadow: 0 1px 2px rgba(0,0,0,.06); }
  .stat .label { color: #6b7280; font-size: 12px; }
  .stat .value { font-size: 19px; font-weight: 600; margin-top: 2px; word-break: break-all; }
  .stat .sub { color: #9ca3af; font-size: 11px; margin-top: 2px; }
  .tabs { display: flex; gap: 4px; padding: 10px 18px 0; border-bottom: 1px solid #e5e7eb; }
  .tab { padding: 8px 16px; cursor: pointer; border-radius: 6px 6px 0 0; border: 1px solid transparent; border-bottom: 0; color: #4b5563; }
  .tab.active { background: #fff; border-color: #e5e7eb; color: #111827; font-weight: 600; }
  main { padding: 14px 18px 40px; }
  section.panel { background: #fff; border-radius: 6px; box-shadow: 0 1px 2px rgba(0,0,0,.06); margin-bottom: 14px; overflow: hidden; }
  section.panel > h2 { margin: 0; padding: 10px 14px; font-size: 13px; background: #f9fafb; border-bottom: 1px solid #eef0f3; color: #374151; }
  .panel-body { padding: 12px 14px; }
  table { width: 100%; border-collapse: collapse; }
  th, td { text-align: left; padding: 7px 10px; border-bottom: 1px solid #f0f2f5; white-space: nowrap; }
  th { color: #6b7280; font-weight: 500; font-size: 12px; background: #fcfcfd; }
  tr:hover td { background: #f8fafc; }
  td.wrap { white-space: normal; word-break: break-all; max-width: 380px; }
  .btn { border: 0; border-radius: 4px; padding: 4px 10px; font-size: 12px; cursor: pointer; background: #e5e7eb; color: #1f2937; }
  .btn:hover { background: #d1d5db; }
  .btn.primary { background: #3b82f6; color: #fff; }
  .btn.danger { background: #ef4444; color: #fff; }
  .btn + .btn { margin-left: 6px; }
  .tag { display: inline-block; padding: 1px 7px; border-radius: 9px; font-size: 11px; background: #e5e7eb; color: #374151; }
  .tag.ok { background: #dcfce7; color: #166534; }
  .tag.bad { background: #fee2e2; color: #991b1b; }
  pre.json { background: #0f172a; color: #e2e8f0; padding: 10px; border-radius: 6px; max-height: 320px; overflow: auto; font-size: 11px; line-height: 1.5; white-space: pre-wrap; word-break: break-all; margin: 8px 0 0; }
  .kv { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 6px 16px; }
  .kv div { font-size: 12px; }
  .kv b { color: #6b7280; font-weight: 500; margin-right: 6px; }
  .form-row { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin-bottom: 10px; }
  .form-row label { color: #6b7280; }
  input[type=text], input[type=number] { border: 1px solid #d1d5db; border-radius: 4px; padding: 5px 8px; font-size: 13px; }
  .hint { color: #6b7280; font-size: 12px; margin: 0 0 10px; }
  .empty { color: #9ca3af; padding: 10px 2px; }
  .toast { position: fixed; right: 18px; bottom: 18px; background: #111827; color: #fff; padding: 9px 14px; border-radius: 6px; font-size: 13px; opacity: 0; transition: opacity .2s; pointer-events: none; z-index: 99; }
  .toast.show { opacity: .95; }
  .toast.err { background: #b91c1c; }
</style>
</head>
<body>
<header>
  <h1>__TITLE__</h1>
  <span class="badge" id="modeBadge">mode=-</span>
  <span class="badge" id="stateBadge">state=-</span>
  <span class="spacer"></span>
  <span id="lastRefresh" style="font-size:12px;color:#9ca3af;">-</span>
  <label><input type="checkbox" id="autoRefresh" checked> 自动刷新(3s)</label>
  <button onclick="refreshAll(true)">刷新</button>
</header>

<div class="stats">
  <div class="stat"><div class="label">生命周期</div><div class="value" id="stState">-</div><div class="sub" id="stReady">-</div></div>
  <div class="stat"><div class="label">版本</div><div class="value" id="stVersion">-</div><div class="sub" id="stInstance">-</div></div>
  <div class="stat"><div class="label">运行时长</div><div class="value" id="stUptime">-</div><div class="sub" id="stPid">-</div></div>
  <div class="stat"><div class="label">在途 HTTP 请求</div><div class="value" id="stActive">-</div><div class="sub" id="stTotal">总请求 -</div></div>
  <div class="stat"><div class="label">CPU</div><div class="value" id="stCpu">-</div><div class="sub" id="stCpuSub">-</div></div>
  <div class="stat"><div class="label">进程内存</div><div class="value" id="stMem">-</div><div class="sub" id="stGc">-</div></div>
</div>

<div class="tabs">
  <div class="tab active" data-tab="lifecycle" onclick="switchTab('lifecycle')">发布</div>
  <div class="tab" data-tab="api" onclick="switchTab('api')">接口</div>
  <div class="tab" data-tab="audit" onclick="switchTab('audit')">审计</div>
</div>

<main>
  <div id="tab-lifecycle">
    <section class="panel">
      <h2>发布生命周期（排空 / 优雅停机）</h2>
      <div class="panel-body">
        <div class="kv" id="lifecycleKv"><div>加载中…</div></div>
        <div style="height:12px"></div>
        <div class="form-row">
          <label>超时(秒)</label><input type="number" id="drainTimeout" min="0" max="3600" placeholder="default" style="width:110px">
          <label>原因</label><input type="text" id="drainReason" placeholder="admin-drain" style="width:240px">
        </div>
        <p class="hint">开始排空：停止接新流量（/ready 返回 503），执行已注册的 drain handler（通知在线玩家 / 刷盘 / 等待房间结束），然后停服退出。立即停机默认超时 0 秒。</p>
        <button class="btn primary" onclick="doLifecycle('drain')">开始排空</button>
        <button class="btn danger" onclick="doLifecycle('shutdown')">立即优雅停机</button>
        <pre class="json" id="lifecycleResult" style="display:none"></pre>
      </div>
    </section>
  </div>

  <div id="tab-api" style="display:none">
    <section class="panel">
      <h2>扩展接口（/admin/api/*，业务方可注册）</h2>
      <div class="panel-body">
        <p class="hint">GET 直接请求；POST 会提示输入 JSON 请求体。POST 调用自动记入审计。</p>
        <div id="routes"><div class="empty">加载中…</div></div>
        <pre class="json" id="apiResult" style="display:none"></pre>
      </div>
    </section>
  </div>

  <div id="tab-audit" style="display:none">
    <section class="panel">
      <h2>最近操作审计</h2>
      <div class="panel-body" id="auditTable"><div class="empty">加载中…</div></div>
    </section>
  </div>
</main>
<div class="toast" id="toast"></div>

<script>
const BASE = "__BASE__";
const ROUTES = __ROUTES__;
let overview = null;

function esc(v) { return String(v == null ? '' : v).replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])); }
function fmtUptime(s) { s = Math.floor(s || 0); const d = Math.floor(s / 86400), h = Math.floor((s % 86400) / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60; return (d ? d + 'd ' : '') + h + 'h ' + m + 'm ' + sec + 's'; }
function fmtTime(t) { return t ? new Date(t).toLocaleString() : '-'; }
function toast(msg, err) { const el = document.getElementById('toast'); el.textContent = msg; el.className = 'toast show' + (err ? ' err' : ''); setTimeout(() => el.className = 'toast', 2500); }

async function api(path, options) {
  const res = await fetch(BASE + path, Object.assign({ headers: { 'Accept': 'application/json' } }, options || {}));
  const text = await res.text();
  let data; try { data = text ? JSON.parse(text) : null; } catch (e) { data = text; }
  if (!res.ok) throw new Error((data && data.message) || ('HTTP ' + res.status));
  return data;
}

function switchTab(tab) {
  document.querySelectorAll('.tab').forEach(el => el.classList.toggle('active', el.dataset.tab === tab));
  ['lifecycle', 'api', 'audit'].forEach(t => { document.getElementById('tab-' + t).style.display = t === tab ? '' : 'none'; });
  if (tab === 'audit') refreshAudit();
  if (tab === 'api') renderRoutes();
}

async function refreshAll(manual) {
  try {
    overview = await api('/api/overview');
    renderOverview();
    if (manual) toast('已刷新');
  } catch (e) { toast(e.message, true); }
}

function renderOverview() {
  const d = overview; if (!d) return;
  const lc = d.lifecycle || {}, p = d.process || {}, srv = d.server || {}, http = d.http || {};
  document.getElementById('modeBadge').textContent = 'mode=' + (srv.mode || '-');
  const badge = document.getElementById('stateBadge');
  badge.textContent = 'state=' + (lc.state || '-');
  badge.className = 'badge ' + String(lc.state || '').toLowerCase();
  document.getElementById('lastRefresh').textContent = '刷新于 ' + new Date().toLocaleTimeString();
  document.getElementById('stState').textContent = lc.state || '-';
  document.getElementById('stReady').textContent = lc.ready ? 'ready' : ('未就绪' + (lc.readyReason ? '：' + lc.readyReason : ''));
  document.getElementById('stVersion').textContent = lc.version || '-';
  document.getElementById('stInstance').textContent = lc.instance || '-';
  document.getElementById('stUptime').textContent = fmtUptime(lc.uptimeSeconds);
  document.getElementById('stPid').textContent = 'PID ' + (p.pid || '-');
  document.getElementById('stActive').textContent = http.active != null ? http.active : '-';
  document.getElementById('stTotal').textContent = '总请求 ' + (http.total != null ? http.total : '-');
  document.getElementById('stCpu').textContent = (p.cpuPercent != null ? p.cpuPercent + '%' : '-');
  document.getElementById('stCpuSub').textContent = (p.processorCount || '-') + ' 核';
  document.getElementById('stMem').textContent = (p.workingSetMb != null ? p.workingSetMb + ' MB' : '-');
  document.getElementById('stGc').textContent = 'GC 堆 ' + (p.gcHeapMb != null ? p.gcHeapMb + ' MB' : '-') + ' / 线程 ' + (p.threadCount != null ? p.threadCount : '-');
  const kv = [
    ['状态', lc.state], ['就绪', lc.ready ? 'true' : 'false'], ['版本', lc.version], ['实例', lc.instance],
    ['排空原因', lc.reason || '-'], ['超时(秒)', lc.timeoutSeconds], ['截止时间', lc.deadlineUnix ? fmtTime(lc.deadlineUtc) : '-'],
    ['排空次数', lc.drainCount], ['上次排空耗时(ms)', lc.lastDrainDurationMs], ['在途请求', lc.activeHttpRequests],
    ['启动时间', fmtTime(lc.startedAtUtc)], ['环境前缀', srv.envPrefix],
  ];
  document.getElementById('lifecycleKv').innerHTML = kv.map(x => '<div><b>' + esc(x[0]) + '</b>' + esc(x[1]) + '</div>').join('');
  renderRoutes();
}

function renderRoutes() {
  const el = document.getElementById('routes'); if (!el || el.dataset.rendered === '1') return;
  if (!ROUTES || !ROUTES.length) { el.innerHTML = '<div class="empty">未注册自定义接口</div>'; el.dataset.rendered = '1'; return; }
  let html = '<table><thead><tr><th>方法</th><th>路径</th><th>说明</th><th>操作</th></tr></thead><tbody>';
  ROUTES.forEach((r, i) => {
    html += '<tr><td><span class="tag">' + esc(r.method) + '</span></td><td>' + esc(BASE + '/api/' + r.path) + '</td><td class="wrap">' + esc(r.description) + '</td><td><button class="btn" onclick="callRoute(' + i + ')">调用</button></td></tr>';
  });
  el.innerHTML = html + '</tbody></table>';
  el.dataset.rendered = '1';
}

async function callRoute(index) {
  const r = ROUTES[index]; const out = document.getElementById('apiResult'); out.style.display = '';
  try {
    let opts = { method: r.method };
    if (r.method === 'POST') {
      const body = prompt('JSON 请求体（可留空）', '{}');
      if (body === null) return;
      opts.headers = { 'Content-Type': 'application/json', 'Accept': 'application/json' };
      opts.body = body;
    }
    const data = await api('/api/' + r.path, opts);
    out.textContent = JSON.stringify(data, null, 2);
    toast('调用成功');
  } catch (e) { out.textContent = 'ERROR: ' + e.message; toast(e.message, true); }
}

async function doLifecycle(kind) {
  const timeout = document.getElementById('drainTimeout').value.trim();
  const reason = document.getElementById('drainReason').value.trim();
  const q = [];
  if (timeout !== '') q.push('timeoutSec=' + encodeURIComponent(timeout));
  if (reason !== '') q.push('reason=' + encodeURIComponent(reason));
  const out = document.getElementById('lifecycleResult'); out.style.display = '';
  try {
    const data = await api('/api/lifecycle/' + kind + (q.length ? '?' + q.join('&') : ''), { method: 'POST' });
    out.textContent = JSON.stringify(data, null, 2);
    toast(kind === 'drain' ? '已开始排空' : '已触发优雅停机');
    refreshAll();
  } catch (e) { out.textContent = 'ERROR: ' + e.message; toast(e.message, true); }
}

async function refreshAudit() {
  const el = document.getElementById('auditTable');
  try {
    const data = await api('/api/audit?limit=100');
    const rows = (data && data.entries) || [];
    if (!rows.length) { el.innerHTML = '<div class="empty">暂无审计记录</div>'; return; }
    let html = '<table><thead><tr><th>时间</th><th>用户</th><th>IP</th><th>动作</th><th>目标</th><th>结果</th><th>消息</th><th>参数</th></tr></thead><tbody>';
    rows.forEach(r => {
      html += '<tr><td>' + esc(r.time) + '</td><td>' + esc(r.user) + '</td><td>' + esc(r.ip) + '</td><td>' + esc(r.action) + '</td><td class="wrap">' + esc(r.target) + '</td><td><span class="tag ' + (r.ok ? 'ok' : 'bad') + '">' + (r.ok ? 'OK' : 'FAIL') + '</span></td><td class="wrap">' + esc(r.message) + '</td><td class="wrap">' + esc(r.args) + '</td></tr>';
    });
    el.innerHTML = html + '</tbody></table>';
  } catch (e) { el.innerHTML = '<div class="empty">加载审计失败：' + esc(e.message) + '</div>'; }
}

refreshAll();
setInterval(() => { if (document.getElementById('autoRefresh').checked) refreshAll(); }, 3000);
setInterval(() => { if (document.getElementById('autoRefresh').checked && document.getElementById('tab-audit').style.display !== 'none') refreshAudit(); }, 3000);
</script>
</body>
</html>
""";
    }
}
