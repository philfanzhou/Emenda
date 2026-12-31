namespace Emenda.Host.Admin;

/// <summary>
/// The admin console single page: a dependency-free server-rendered document
/// with inline styles and vanilla script. It restores the hosted-login
/// session, offers the OIDC sign-in navigation, and manages the caller
/// credentials through <c>/admin/api/callers</c>. No secret is persisted in
/// the browser: created keys are shown once and everything else stays
/// server-side.
/// </summary>
internal static class CallerPage
{
    public static string Render(AdminConsoleRenderState state) => $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Emenda 管理控制台</title>
<style>
{{ConsoleLayout.Styles}}
.toolbar,.table-foot,.config { padding:14px 22px; }
.toolbar,.table-foot { border-bottom:1px solid var(--line); }
.filters { display:flex; border-radius:7px; background:#f0f1f5; padding:3px; }
.filters button { border:0; color:var(--muted); background:transparent; }
.filters button[aria-pressed=true] { color:var(--accent); background:white; box-shadow:0 1px 3px #20203920; }
table { width:100%; border-collapse:collapse; text-align:left; }
th { background:#f8f9fb; color:var(--muted); font-size:12px; }
th,td { padding:12px 17px; border-bottom:1px solid #e9ecf2; }
td { font-size:14px; overflow-wrap:anywhere; } td:first-child { max-width:260px; } td:last-child { white-space:nowrap; }
td code { background:#f3f4f8; border-radius:4px; padding:3px 7px; }
.link { color:var(--accent); border-color:transparent; }
.table-foot { border:0; } .config { margin-top:15px; } .config p { margin-top:10px; }
dialog { width:min(480px,90vw); border:1px solid var(--line); border-radius:12px; color:var(--ink); padding:23px; }
dialog::backdrop { background:#21264055; }
dialog input { display:block; width:100%; margin:5px 0 14px; }
dialog label { font-size:14px; font-weight:600; }
dialog .permissions { margin:10px 0 16px; display:grid; gap:6px; }
.permissions label { display:flex; align-items:center; gap:8px; font-weight:400; }
.permissions input { margin:0; width:auto; }
dialog { max-height:90vh; overflow:auto; }
dialog h2 { margin-bottom:14px; overflow-wrap:anywhere; }
#mcpKeys>div { display:flex; justify-content:space-between; align-items:center; gap:8px; padding:10px 0; border-bottom:1px solid var(--line); }
#mcpKeys { max-height:30vh; overflow:auto; margin-bottom:16px; }
#mcpKeys span { overflow-wrap:anywhere; }
#mcpKeys button { flex:none; }
#newKey { overflow-wrap:anywhere; display:block; padding:12px; border-radius:6px; background:var(--tint); margin:10px 0; user-select:all; }
@media(max-width:780px) {
  .toolbar,.table-foot,.config {padding:12px 16px}
  .toolbar input {width:100%}
  #console table,#console tbody {display:block}
  #console thead {position:absolute;width:1px;height:1px;overflow:hidden;clip-path:inset(50%)}
  #callerRows tr {display:grid;gap:6px;padding:14px 16px;border-bottom:1px solid var(--line)}
  #callerRows td {padding:0;border:0;max-width:none;white-space:normal}
  #callerRows td[data-label] {display:grid;grid-template-columns:6em minmax(0,1fr);align-items:baseline;gap:0 8px}
  #callerRows td[data-label]::before {content:attr(data-label);color:var(--muted);font-size:12px}
  #callerRows td[data-label]>* {grid-column:2;justify-self:start}
  #callerRows td:last-child:not(:first-child) {margin-top:4px}
  .page-title {align-items:start}
}
</style>
</head>
<body>
{{ConsoleLayout.Header("/admin/callers")}}
<main id="main-content">
  <div id="authError" class="notice error hidden" role="status"></div>
  <section id="loginCard" class="card login-hero hidden">
    <h2>管理员登录</h2>
    <p>登录后可管理调用方凭据与访问权限。</p>
    <button id="signIn" class="primary" type="button">使用统一身份登录</button>
  </section>
  <section id="console" class="hidden">
    <div class="page-title"><div><h1>调用方凭据</h1><p class="muted">管理服务凭据和权限。支持 <code>X-Api-Key</code>，兼容 <code>X-Emenda-Api-Key</code>。</p></div>
      <button id="openCreate" disabled class="primary" type="button">＋ 新建调用方</button></div>
    <div class="card"><div class="toolbar spread">
      <div class="filters" aria-label="按状态筛选"><button data-filter="all">全部</button><button data-filter="on">已启用</button><button data-filter="off">已停用</button></div>
      <input type="search" id="search" aria-label="搜索调用方名称或备注" placeholder="搜索调用方名称或备注">
    </div><table><thead><tr><th>调用方 / 备注</th><th>密钥</th><th>来源</th><th>状态</th><th>更新时间（本地）</th><th>操作</th></tr></thead>
      <tbody id="callerRows"><tr><td colspan="6">正在读取调用方…</td></tr></tbody></table>
      <div id="count" class="table-foot muted" role="status"></div></div>
    <details class="card config"><summary>凭据来源说明</summary><p>动态凭据覆盖同名部署配置。静态条目由部署配置管理；如需授予试卷运维权限，请先生成同名动态凭据，旧密钥会失效。</p>
      <p class="muted">部署配置 <code>Emenda:Security:Callers</code> · 动态存储 <code>{{System.Net.WebUtility.HtmlEncode(state.DynamicPath)}}</code></p></details>
    <dialog id="createDialog" aria-labelledby="createTitle"><form id="createForm">
      <h2 id="createTitle">新建调用方</h2><label>调用方名称<input id="newName" maxlength="128" placeholder="例如 study-platform" required></label>
      <label>备注（可选）<input id="newNote"></label>
      <div id="createScopes" class="permissions"></div>
      <label>有效期至（本地时间，可选）<input type="datetime-local" id="newExpiry"></label>
      <div class="row"><button class="primary" id="create">创建凭据</button><button type="button" data-close>取消</button></div>
    </form></dialog>
    <dialog id="mcpDialog" aria-labelledby="mcpTitle">
      <h2 id="mcpTitle">MCP 只读密钥</h2>
      <p class="muted">每个密钥仅允许读取该调用方可见的一名学生的已确认错题。请为每个客户端单独签发。</p>
      <div id="mcpKeys"></div>
      <form id="mcpForm">
        <label>用途<input id="mcpLabel" maxlength="80" placeholder="例如 WorkBuddy" required></label>
        <label>学生 ID<input id="mcpStudent" maxlength="36" required></label>
        <div class="row"><button class="primary" id="issueMcp">签发只读密钥</button><button type="button" data-close>关闭</button></div>
      </form>
    </dialog>
    <dialog id="scopeDialog" aria-labelledby="scopeTitle"><form id="scopeForm">
      <h2 id="scopeTitle"></h2><p class="muted">保存后仅授予勾选的权限。批阅服务需要单独配置身份和数据归属。</p>
      <div id="editScopes" class="permissions"></div>
      <label>有效期至（本地时间，留空为长期有效）<input type="datetime-local" id="editExpiry"></label>
      <div class="row"><button class="primary" id="saveAccess">保存权限</button><button type="button" data-close>取消</button></div>
    </form></dialog>
    <dialog id="actionDialog" aria-labelledby="actionTitle"><h2 id="actionTitle"></h2><div id="actions" class="row"></div></dialog>
    <dialog id="keyDialog" aria-labelledby="keyTitle"><h2 id="keyTitle"></h2><p class="muted">密钥仅显示一次，请复制并妥善保存。</p><code id="newKey"></code><button type="button" data-close>关闭</button></dialog>
  </section>
</main>
<script>
(function () {
  'use strict';
  var authErrors = {
    signInFailed: '登录失败，请重试。',
    notAdmin: '当前账户没有管理员权限。',
    identityUnavailable: '无法连接身份服务，请稍后重试。'
  };
  var authErrorBanner = document.getElementById('authError');
  var params = new URLSearchParams(window.location.search);
  if (params.get('authError')) {
    authErrorBanner.textContent = authErrors[params.get('authError')] || '登录失败。';
    authErrorBanner.classList.remove('hidden');
  }
  if (params.get('authResult') === 'signedOut') {
    authErrorBanner.textContent = '已退出登录。';
    authErrorBanner.className = 'notice info';
  }
  if (params.get('authResult') === 'localOnly') {
    authErrorBanner.textContent = '已退出本应用，统一登录退出未完成；再次登录可能自动恢复身份。';
    authErrorBanner.className = 'notice info';
  }

  function show(which) {
    if (which === 'login') {
      document.querySelectorAll('dialog[open]').forEach(dialog => dialog.close());
      document.getElementById('logout').hidden = true;
      document.getElementById('who').textContent = '';
    }
    document.getElementById('loginCard').classList.toggle('hidden', which !== 'login');
    document.getElementById('console').classList.toggle('hidden', which !== 'console');
  }

  function fetchJson(url, options) {
    options = options || {};
    options.headers = options.headers || {};
    options.credentials = 'same-origin';
    return fetch(url, options).then(function (response) {
      if (response.status === 401) { show('login'); throw new Error('unauthenticated'); }
      if (!response.ok) return response.json().then(function (body) {
        throw new Error((body && body.message) || ('HTTP ' + response.status));
      });
      return response.status === 204 ? null : response.json();
    });
  }

  var csrfPromise = null;
  function csrfToken() {
    if (csrfPromise) return csrfPromise;
    csrfPromise = fetch('/admin/auth/oidc/csrf', { credentials: 'same-origin' })
      .then(function (r) { if (!r.ok) throw new Error('csrf'); return r.json(); })
      .then(function (body) { return body.token; })
      .finally(function () { setTimeout(function () { csrfPromise = null; }, 0); });
    return csrfPromise;
  }
  function withCsrf(method, url, body) {
    return csrfToken().then(function (token) {
      return fetchJson(url, {
        method: method,
        headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token },
        body: body === undefined ? undefined : JSON.stringify(body)
      });
    });
  }

  const $ = id => document.getElementById(id);
  const labels = { all:'全部', on:'已启用', off:'已停用' };
  let lastCallers = [], filter = 'all', loading = true, loadError = '';
  function element(tag, text, style) {
    const el = document.createElement(tag);
    el.textContent = text;
    if (style) el.className = style;
    return el;
  }
  function action(label, handler, style) {
    const btn = element('button', label, style);
    btn.type = 'button';
    btn.onclick = async () => {
      btn.disabled = true;
      try { await handler(); }
      catch (error) { if (error.message !== 'unauthenticated') alert(error.message); }
      finally { btn.disabled = false; }
    };
    return btn;
  }
  function renderCallers() {
    const rows = $('callerRows');
    rows.replaceChildren();
    $('openCreate').disabled = loading || !!loadError;
    if (loading || loadError) {
      const cell = rows.insertRow().insertCell(); cell.colSpan = 6;
      if (loading) cell.textContent = '正在读取调用方…';
      else cell.append('读取失败：' + loadError + ' ', action('重试', reload));
      $('count').textContent = '';
      return;
    }
    const term = $('search').value.trim().toLowerCase();
    const visible = lastCallers.filter(c => (filter === 'all' || c.enabled === (filter === 'on'))
      && (c.name + ' ' + (c.note || '')).toLowerCase().includes(term));
    const counts = { all:lastCallers.length, on:lastCallers.filter(c => c.enabled).length };
    counts.off = counts.all - counts.on;
    document.querySelectorAll('[data-filter]').forEach(b => {
      const key = b.dataset.filter;
      b.textContent = labels[key] + ' ' + counts[key];
      b.setAttribute('aria-pressed', String(key === filter));
    });
    visible.forEach(c => {
      const row = rows.insertRow(), name = row.insertCell();
      name.append(element('strong', c.name), element('div', c.note || '—', 'muted'));
      const dynamic = c.source === 'dynamic';
      name.append(element('div', c.scopes == null ? '兼容原有授权' : c.scopes.join(' · ') || '未授权', 'muted'));
      if (c.expiresAt) name.append(element('div', '到期时间 ' + new Date(c.expiresAt).toLocaleString('zh-CN'), 'muted'));
      row.insertCell().append(element(dynamic ? 'code' : 'span', dynamic ? c.maskedKey : '由部署配置保管'));
      row.insertCell().textContent = dynamic ? '数据库' : '部署配置';
      row.insertCell().append(
        element('span', c.enabled ? '已启用' : '已停用', c.enabled ? 'pill correct' : 'pill'),
        element('div', c.canOperateExtractions ? '试卷运维：已授权' : '试卷运维：未授权', 'muted'));
      row.insertCell().textContent = c.updatedAtUtc ? new Date(c.updatedAtUtc).toLocaleString('zh-CN', {hour12:false}) : '—';
      const actions = row.insertCell();
      if (dynamic) {
        actions.append(action('更多', () => openActions(c)));
      } else actions.append(action('转为动态凭据', () => rotateCaller(c)));
      if (c.mcpKeys) actions.append(action('MCP 密钥 (' + c.mcpKeys.length + ')', () => openMcp(c), 'link'));
      const headings = rows.closest('table').tHead.rows[0].cells;
      for (let i = 1; i < actions.cellIndex; i++) row.cells[i].dataset.label = headings[i].textContent;
    });
    if (!visible.length) {
      const cell = rows.insertRow().insertCell(); cell.colSpan = 6;
      cell.textContent = lastCallers.length ? '没有匹配的调用方。' : '暂无调用方。';
    }
    $('count').textContent = '显示 ' + visible.length + ' / ' + lastCallers.length + ' 个调用方';
  }
  function callerUrl(c) { return '/admin/api/callers/' + encodeURIComponent(c.name); }
  function openMcp(c) {
    const dialog = $('mcpDialog'), form = $('mcpForm');
    let pending = false;
    function setPending(value) {
      pending = value;
      dialog.querySelectorAll('button, input').forEach(control => { control.disabled = value; });
      $('issueMcp').disabled = value || !c.enabled;
    }
    dialog.oncancel = event => { if (pending) event.preventDefault(); };
    $('mcpTitle').textContent = c.name + ' · MCP 只读密钥';
    $('mcpKeys').replaceChildren();
    for (const key of c.mcpKeys) {
      const row = element('div', '');
      const info = element('span', key.label);
      info.append(element('div', '学生 ' + key.studentId + ' · ' + new Date(key.createdAt).toLocaleString('zh-CN', {hour12:false}), 'muted'));
      info.append(element('div', '编号 ' + key.id, 'muted'));
      row.append(info, action('轮换', async () => {
        if (pending || !confirm('为学生 ' + key.studentId + ' 重新签发 ' + key.label + '？旧密钥会立即失效。')) return;
        setPending(true);
        try {
          const result = await withCsrf('POST', '/admin/api/mcp-keys/' + key.id + '/rotate');
          dialog.close();
          showKey('MCP 只读密钥 · 编号 ' + key.id, result.data.token);
          await reload();
        } catch (error) { if (error.message !== 'unauthenticated') alert(error.message); }
        finally { setPending(false); }
      }), action('撤销', async () => {
        if (pending || !confirm('撤销 ' + key.label + ' 的只读密钥？\n学生 ' + key.studentId + '\n编号 ' + key.id)) return;
        setPending(true);
        try {
          await withCsrf('DELETE', '/admin/api/mcp-keys/' + key.id);
          dialog.close(); await reload();
        } finally { setPending(false); }
      }));
      $('mcpKeys').append(row);
    }
    form.reset();
    $('issueMcp').disabled = !c.enabled;
    form.onsubmit = async event => {
      event.preventDefault();
      if ($('issueMcp').disabled) return;
      const studentId = $('mcpStudent').value.trim(), label = $('mcpLabel').value.trim();
      if (!studentId || !label || !confirm('允许 ' + label + ' 读取学生 ' + studentId + ' 的已确认错题？')) return;
      setPending(true);
      try {
        const result = await withCsrf('POST', '/admin/api/mcp-keys', {caller:c.name, studentId, label});
        dialog.close();
        showKey('MCP 只读密钥 · 仅显示一次 · 编号 ' + result.data.id, result.data.token);
        await reload();
      } catch (error) { if (error.message !== 'unauthenticated') alert(error.message); }
      finally { setPending(false); }
    };
    dialog.showModal();
  }
  const scopeNames = {
    'product.access':'产品 API 访问', 'extraction.operate':'跨调用方试卷运维',
    'review.read':'批阅读取', 'review.write':'批阅保存', 'review.tasks':'批阅任务与反馈',
    'mistake.collect':'错题收录', 'mistake.recrop':'错题重裁', 'mistake.sync':'错题纠正同步'
  };
  function showScopes(id, selected) {
    const list = $(id);
    list.replaceChildren();
    for (const [value, text] of Object.entries(scopeNames)) {
      const label = element('label', text + ' · ' + value);
      const box = document.createElement('input');
      box.type = 'checkbox'; box.value = value; box.checked = selected.includes(value);
      label.prepend(box); list.append(label);
    }
  }
  function permissions(id, date) {
    const scopes = Array.from($(id).querySelectorAll('input:checked'), b => b.value);
    if (scopes.includes('product.access') && scopes.some(s => /^(review|mistake)[.]/.test(s)))
      throw new Error('批阅服务需使用独立凭据，请勿同时授予产品 API 访问权限。');
    if (scopes.includes('extraction.operate') && !scopes.includes('product.access'))
      throw new Error('试卷运维需要产品 API 访问权限。');
    return { scopes, expiresAt: $(date).value ? new Date($(date).value).toISOString() : null };
  }
  function editScopes(c) {
    const dialog = $('scopeDialog');
    $('scopeTitle').textContent = '权限与有效期 · ' + c.name;
    showScopes('editScopes', c.scopes ?? ['product.access', ...(c.canOperateExtractions ? ['extraction.operate'] : [])]);
    const date = c.expiresAt && new Date(c.expiresAt);
    $('editExpiry').value = date ? new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0,16) : '';
    $('scopeForm').onsubmit = async event => {
      event.preventDefault();
      if (c.scopes == null && !confirm('切换到显式权限后，原有双密钥批阅通道将不再对该凭据生效。确认继续？')) return;
      $('saveAccess').disabled = true;
      try {
        await withCsrf('PUT', callerUrl(c), permissions('editScopes', 'editExpiry'));
        dialog.close(); await reload();
      } catch (error) { if (error.message !== 'unauthenticated') alert(error.message); }
      finally { $('saveAccess').disabled = false; }
    };
    dialog.showModal();
  }
  async function rotateCaller(c) {
    if (!confirm('轮换 ' + c.name + ' 的密钥？原密钥会立即失效，同名部署凭据将被覆盖。')) return;
    $('actionDialog').close();
    const result = await withCsrf('POST', callerUrl(c) + '/rotate');
    showKey('已轮换 ' + c.name, result.data.apiKey); await reload();
  }
  function openActions(c) {
    const dialog = $('actionDialog');
    $('actionTitle').textContent = c.name;
    $('actions').replaceChildren(
      action('权限与有效期', () => { dialog.close(); editScopes(c); }),
      action('轮换密钥', () => rotateCaller(c)),
      action(c.enabled ? '停用' : '启用', async () => {
        if (c.enabled && !confirm('停用 ' + c.name + '？使用其密钥的请求将被拒绝。')) return;
        dialog.close(); await withCsrf('PUT', callerUrl(c), {enabled:!c.enabled}); await reload();
      }),
      action(c.canOperateExtractions ? '撤销试卷运维权限' : '授予试卷运维权限', async () => {
        const grant = !c.canOperateExtractions;
        const message = grant
          ? '允许 ' + c.name + ' 查询和删除所有调用方的试卷任务？'
          : '撤销 ' + c.name + ' 的试卷运维权限？';
        if (!confirm(message)) return;
        dialog.close(); await withCsrf('PUT', callerUrl(c), {canOperateExtractions:grant}); await reload();
      }),
      action('删除', async () => {
        if (!confirm('删除 ' + c.name + '？该调用方的业务密钥和全部 MCP 密钥都会失效。')) return;
        dialog.close(); await withCsrf('DELETE', callerUrl(c)); await reload();
      }, 'danger'), action('取消', () => dialog.close()));
    dialog.showModal();
  }
  function showKey(title, key) {
    $('keyTitle').textContent = title; $('newKey').textContent = key; $('keyDialog').showModal();
  }
  $('keyDialog').onclose = () => { $('newKey').textContent = ''; };
  document.querySelectorAll('[data-close]').forEach(b => b.onclick = () => b.closest('dialog').close());
  document.querySelectorAll('[data-filter]').forEach(b => b.onclick = () => { filter = b.dataset.filter; renderCallers(); });
  $('search').oninput = renderCallers;
  let requestNumber = 0;
  async function reload() {
    const generation = ++requestNumber;
    loading = true; loadError = ''; renderCallers();
    try {
      const body = await fetchJson('/admin/api/callers');
      if (generation !== requestNumber) return;
      lastCallers = body.data; loading = false; renderCallers();
    } catch (error) {
      if (generation !== requestNumber || error.message === 'unauthenticated') return;
      loading = false; loadError = error.message || '未知错误'; renderCallers();
    }
  }
  $('openCreate').onclick = () => {
    showScopes('createScopes', []);
    $('createDialog').showModal();
  };
  $('createDialog').oncancel = event => { if ($('create').disabled) event.preventDefault(); };
  $('createForm').onsubmit = async event => {
    event.preventDefault();
    if (loading || loadError || $('create').disabled) return;
    const name = $('newName').value.trim(), note = $('newNote').value.trim();
    if (!name) { $('newName').focus(); return; }
    const existing = lastCallers.find(c => c.name.toLowerCase() === name.toLowerCase());
    if (existing) { alert('调用方名称已存在，请使用轮换密钥操作。'); return; }
    $('createDialog').querySelector('[data-close]').disabled = true;
    $('create').disabled = true;
    try {
      const result = await withCsrf('POST', '/admin/api/callers', {name, note, ...permissions('createScopes', 'newExpiry')});
      $('createDialog').close(); $('createForm').reset(); showKey('已创建 ' + name, result.data.apiKey); await reload();
    } catch (error) { if (error.message !== 'unauthenticated') alert('创建失败：' + error.message); }
    finally { $('create').disabled = false; $('createDialog').querySelector('[data-close]').disabled = false; }
  };
  document.getElementById('signIn').onclick = function () {
    window.location.href = '/admin/auth/oidc/start?returnUrl=%2Fadmin%2Fcallers';
  };
  document.getElementById('logout').onclick = function () {
    withCsrf('POST', '/admin/auth/oidc/logout').then(function (body) {
      if (body && body.logoutUrl) { window.location.href = body.logoutUrl; return; }
      window.location.href = '/admin?authResult=localOnly';
    }).catch(function () {
      authErrorBanner.textContent = '退出未完成，请重试。';
      authErrorBanner.className = 'notice error';
    });
  };

  fetch('/admin/auth/oidc/session', { credentials: 'same-origin' }).then(function (r) {
    if (r.status === 503) { $('signIn').disabled = true; document.querySelector('.login-hero p').textContent = '管理端未配置（Emenda:Admin:Oidc 缺少必要配置）。'; show('login'); return null; }
    if (!r.ok) { show('login'); return null; }
    return r.json();
  }).then(function (body) {
    if (!body || !body.data || !body.data.authenticated) { show('login'); return; }
    document.getElementById('who').textContent = body.data.username || '管理员';
    document.getElementById('logout').hidden = false;
    show('console');
    reload();
  }).catch(function () { show('login'); });
})();
</script>
</body>
</html>
""";
}

/// <summary>Values the page template interpolates.</summary>
public sealed record AdminConsoleRenderState(string DynamicPath)
{
    public static AdminConsoleRenderState For(string? dynamicPath) =>
        new(string.IsNullOrWhiteSpace(dynamicPath) ? "未启用（Emenda:Security:DynamicCallers:Path 为空）" : dynamicPath);
}
