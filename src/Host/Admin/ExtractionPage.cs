namespace Emenda.Host.Admin;

/// <summary>Cookie-authenticated extraction workspace. All writes are explicit and carry the session antiforgery token.</summary>
internal static class ExtractionPage
{
    public static string Render(bool analysisEnabled) => $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="referrer" content="same-origin">
<title>试卷分析 · Emenda</title>
<style>
{{ConsoleLayout.Styles}}
.workspace { display:grid; grid-template-columns:250px minmax(0,1fr); gap:18px; align-items:start; }
aside { position:sticky; top:12px; }
.queue-head,.queue-footer { padding:14px 16px; }
.queue-head { border-bottom:1px solid var(--line); }
.queue-footer { border-top:1px solid var(--line); }
.queue-footer button { padding:4px 7px; }
.job-list { list-style:none; padding:5px 7px; margin:0; max-height:55vh; overflow:auto; }
.job-list button { width:100%; border:1px solid transparent; text-align:left; padding:10px 9px; }
.job-list button[aria-current=true] { background:var(--tint); border-color:#c6bde5; }
.job-list .delete-task { width:auto; text-align:center; margin:0 9px 8px; }
.cleanup-status { margin:8px 7px; padding:8px; border-top:1px solid var(--line); }
.job-list .spread { gap:4px; } .job-list strong { overflow-wrap:anywhere; }
.task-head,.section-body { padding:20px 22px; }
.task-head p,.read-text { margin-top:5px; }
.tabs,.question-nav { display:flex; gap:12px; border-bottom:1px solid var(--line); padding:0 22px; }
.tabs button { border:0; border-radius:0; border-bottom:2px solid transparent; padding:9px 3px; color:var(--muted); }
.tabs button[aria-pressed=true] { border-color:var(--accent); color:var(--accent); }
.question-nav { gap:7px; padding:12px 22px; background:#fafafd; overflow-x:auto; }
.question-nav button { white-space:nowrap; font-size:13px; }
.question-nav button[aria-pressed=true] { background:var(--tint); border-color:#b2a5da; color:var(--accent); }
.evidence,.answers { display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:18px; }
.evidence { margin:16px 0; } .evidence h4 { margin:0 0 6px; font-size:13px; color:var(--muted); }
.answers { gap:8px; margin:12px 0; } .answers>div { background:var(--canvas); padding:10px 12px; border-radius:6px; }
.read-text { overflow-wrap:anywhere; white-space:pre-wrap; } .evidence p { margin-bottom:12px; }
figure { margin:0; min-width:0; } .crops figure { border:1px solid var(--line); border-radius:7px; overflow:hidden; margin-bottom:10px; }
.crops img,.source-list img { display:block; width:100%; height:auto; max-height:370px; object-fit:contain; background:#f2f3f6; }
.crops img { padding:18px; } figcaption { padding:8px 12px; overflow-wrap:anywhere; }
.source-list { display:grid; grid-template-columns:repeat(auto-fill,minmax(175px,1fr)); gap:14px; }
.source-list img { height:145px; } .source-list .mono { padding:0 12px; }
.preview-trigger { display:block; width:100%; padding:0; border:0; cursor:zoom-in; }
.empty { padding:22px; color:var(--muted); }
.section-body details,.section-body .question { margin-top:14px; }
summary { padding:7px 0; }
.hint {border-top:1px solid var(--line);padding:10px 0;margin-top:12px}
.hint form {display:grid;gap:8px;margin:8px 0}
.hint textarea {display:block;width:100%;min-height:80px;margin-top:4px;resize:vertical}
.hint button {justify-self:start}
.history-list li { padding:5px 0; overflow-wrap:anywhere; }
#queueToggle {display:none}
.tabs {flex-wrap:wrap;gap:4px 12px}
.task-head h2 {overflow-wrap:anywhere}
@media(max-width:780px) {
  #queueToggle {display:block;width:100%;background:transparent;color:var(--accent);border:0;padding:12px;text-align:left}
  #queueToggle::after {content:'▾';float:right}
  #queueToggle[aria-expanded=true]::after {content:'▴'}
  #queueToggle[aria-expanded=false] + #queueBody {display:none}
  .task-head,.section-body {padding:16px}
  .tabs,.question-nav {padding-inline:14px}
  .tabs {gap:0 8px}
  .tabs button {font-size:13px;white-space:nowrap}
  .workspace .task-head h2 {min-width:0}
}
</style>
</head>
<body>
{{ConsoleLayout.Header("/admin/extractions")}}
<main id="main-content">
  <div id="message" class="notice" role="status" aria-live="polite" hidden></div>
  <section id="login" class="panel login-hero" hidden>
    <h2>管理员登录</h2>
    <p id="loginHelp">登录后可查看试卷原图、核对判题结果和提交分析提示。</p>
    <a class="button primary" href="/admin/auth/oidc/start?returnUrl=%2Fadmin%2Fextractions" target="_blank" rel="noopener">在新标签登录</a>
    <button id="checkSession" type="button">重新检查会话</button>
  </section>
  <div id="console" hidden>
    <div class="page-title"><div><h1 id="pageTitle">试卷分析</h1>
      <p id="pageHelp" class="muted">核对错题入库结果，或补充提示让 AI 重新分析。</p>
    </div></div>
    <div class="workspace" id="workspace">
      <aside id="taskList" class="panel" aria-labelledby="listTitle">
        <button id="queueToggle" type="button" aria-expanded="false" aria-controls="queueBody">查看任务列表</button>
        <div id="queueBody"><div class="queue-head">
          <h2 id="listTitle">入库任务</h2>
          {{ConsoleLayout.StudentPicker}}
          <div id="listMessage" role="status" class="muted"></div>
        </div>
        <ol id="jobs" class="job-list"></ol>
        <div id="cleanupStatus" class="cleanup-status" hidden><p id="cleanupMessage" role="status"></p><div class="row"><button id="checkCleanup" type="button">查询清理状态</button><button id="retryCleanup" type="button" class="danger" hidden>重试清理</button></div></div>
        <div class="queue-footer spread"><button id="previous" type="button" disabled>上一页</button><span id="pageLabel" class="muted">第 1 页</span><button id="next" type="button" disabled>下一页</button></div></div>
      </aside>
      <section id="detail" class="panel" aria-label="任务详情"><p class="empty">选择入库任务，查看判题结果和原图。</p></section>
    </div>
  </div>
</main>
{{ConsoleLayout.ImagePreview}}

<script>
(function () {
  'use strict';
  // No write is retried by request(), polling, session restoration or list refresh.
  const ROOT = '/admin/api/extractions';
  const analysisEnabled = {{(analysisEnabled ? "true" : "false")}};
  const MAX_POLLS = 60;
  const statusNames = { Staging:'原图校验中', Queued:'排队中', Running:'识别与判错中', Succeeded:'处理完成', Failed:'处理失败' };
  const outcomeNames = { correct:'正确', incorrect:'错误', unknown:'无法判断' };
  const state = { authenticated:false, page:1, filter:'', list:[], job:null, selectedId:null, loading:0, pollEpoch:0, pollTimer:null, pollCount:0, polling:false, busy:false, section:'判题结果', questionId:null, retryKeys:new Map() };
  let cleanupJobId = null;
  const $ = id => document.getElementById(id);
  function uuid() {
    // getRandomValues remains available on the documented LAN HTTP profile.
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    bytes[6] = (bytes[6] & 0x0f) | 0x40;
    bytes[8] = (bytes[8] & 0x3f) | 0x80;
    const hex = Array.from(bytes, value => value.toString(16).padStart(2, '0')).join('');
    return hex.slice(0, 8) + '-' + hex.slice(8, 12) + '-' + hex.slice(12, 16) + '-' + hex.slice(16, 20) + '-' + hex.slice(20);
  }
  function node(tag, text, className) {
    const element = document.createElement(tag);
    if (text !== undefined && text !== null) element.textContent = String(text);
    if (className) element.className = className;
    return element;
  }
  function button(text, action, className) {
    const element = node('button', text, className);
    element.type = 'button'; element.addEventListener('click', action); return element;
  }
  function notice(id, text, kind) {
    const target = $(id); target.textContent = text; target.className = 'notice' + (kind ? ' ' + kind : ''); target.hidden = !text;
    target.setAttribute('role', kind === 'error' ? 'alert' : 'status');
  }
  function date(value) { return new Date(value).toLocaleString('zh-CN', { hour12:false }); }
  function jobUrl(id) { return ROOT + '/' + encodeURIComponent(id); }
  function isActive(job) { return ['Staging','Queued','Running'].includes(job.status); }
  function showLogin(text) {
    if ($('imagePreview').open) $('imagePreview').close();
    $('who').textContent = '';
    state.authenticated = false; stopPolling(); $('login').hidden = false; $('console').hidden = true; $('logout').hidden = true;
    if (text) $('loginHelp').textContent = text;
  }
  async function request(url, options, timeout = 30000) {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeout);
    try {
      const response = await fetch(url, { ...options, credentials:'same-origin', cache:'no-store', redirect:'error', signal:controller.signal });
      let body = null;
      if ((response.headers.get('content-type') || '').includes('application/json')) body = await response.json();
      if (response.status === 401) showLogin('会话已过期。请重新登录后检查会话。');
      if (!response.ok || (body && body.success === false)) {
        const error = new Error((body && (body.errorCode || body.message)) || 'HTTP ' + response.status);
        error.status = response.status; throw error;
      }
      if (!body) throw new Error('服务未返回 JSON，未将响应视为成功。');
      return body;
    } catch (error) {
      if (error.name === 'AbortError') throw new Error('请求超时，结果尚未确认。请先查询状态，任何写入都不会自动重放。');
      throw error;
    } finally { clearTimeout(timer); }
  }
  async function write(method, url, value, timeout) {
    const csrf = await request('/admin/auth/oidc/csrf');
    if (typeof csrf.token !== 'string' || !csrf.token) throw new Error('无法取得 CSRF 令牌，未发送写入。');
    return request(url, { method, headers:{ 'X-CSRF-TOKEN':csrf.token, 'Content-Type':'application/json' },
      body:JSON.stringify(value) }, timeout);
  }
  async function checkSession() {
    try {
      const response = await request('/admin/auth/oidc/session');
      if (!response.data || !response.data.authenticated) { showLogin(); return; }
      state.authenticated = true; $('who').textContent = response.data.username || '管理员'; $('login').hidden = true; $('console').hidden = false; $('logout').hidden = false;
      await loadList();
    } catch (error) { showLogin(error.status === 503 ? '管理端尚未配置统一身份登录。' : '无法恢复管理员会话：' + error.message); }
  }
  $('checkSession').onclick = checkSession;
  $('logout').onclick = async function () {
    try {
      const body = await write('POST', '/admin/auth/oidc/logout');
      stopPolling();
      const target = body.logoutUrl ? new URL(body.logoutUrl, location.origin) : null;
      if (target && ['https:','http:'].includes(target.protocol)) location.assign(target.href);
      else location.assign('/admin?authResult=localOnly');
    } catch (error) { notice('message', '退出失败：' + error.message, 'error'); }
  };
  let listEpoch = 0;
  const entry = new URLSearchParams(location.search);
  let linkedJob = entry.get('job');
  state.filter = (entry.get('studentId') || '').slice(0,36);
  state.page = Math.max(1, Math.min(Number.parseInt(entry.get('page'), 10) || 1, 100000));
  setupStudentPicker(state.filter, request, id => {
    linkedJob = null; stopPolling(); state.loading++; state.selectedId = null; state.job = null;
    state.list = []; renderList(); renderJob();
    cleanupJobId = null; $('cleanupStatus').hidden = true;
    state.filter = id; state.page = 1;
    history.replaceState(null, '', location.pathname + (id ? '?' + new URLSearchParams({studentId:id}) : ''));
    loadList();
  });
  async function loadList(refreshDetail = true, keepSelection = false) {
    if (state.busy) return;
    const epoch = ++listEpoch;
    if (!state.filter) {
      $('detail').inert = false; $('previous').disabled = true; $('next').disabled = true;
      $('pageLabel').textContent = ''; $('listMessage').textContent = '请选择学生或输入完整学生 ID。';
      if (linkedJob) { const id = linkedJob; linkedJob = null; await selectJob(id); }
      else if (!state.job) expandQueue(true);
      return;
    }
    $('detail').inert = true;
    $('listMessage').textContent = '读取中…'; $('previous').disabled = true; $('next').disabled = true;
    try {
      const query = new URLSearchParams({ page:String(state.page), studentId:state.filter });
      const body = await request(ROOT + '/summary?' + query);
      if (epoch !== listEpoch) return;
      if (!body.data.items.length && state.page > 1) {
        state.page = 1; await loadList(refreshDetail, keepSelection); return;
      }
      state.list = body.data.items; renderList();
      $('listMessage').textContent = state.list.length ? '' : '未找到入库任务。';
      $('previous').disabled = state.page <= 1; $('next').disabled = !body.data.nextPage; $('pageLabel').textContent = '第 ' + state.page + ' 页';
      if (keepSelection) return;
      if (linkedJob) {
        const id = linkedJob; linkedJob = null; await selectJob(id);
      } else if (!state.list.some(job => job.id === state.selectedId)) {
        if (state.list.length) await selectJob(state.list[0].id);
        else {
          expandQueue(true); stopPolling(); state.loading++; state.selectedId = null; state.job = null;
          renderJob();
        }
      } else if (!state.job || state.job.id !== state.selectedId) await selectJob(state.selectedId);
      else if (refreshDetail) await refreshCurrent(false);
    } catch (error) { if (epoch === listEpoch) { expandQueue(true); $('listMessage').textContent = '列表读取失败：' + error.message; $('previous').disabled = state.page <= 1; } }
    finally { if (epoch === listEpoch) $('detail').inert = false; }
  }
  function renderList() {
    $('jobs').replaceChildren();
    state.list.forEach(job => {
      const li = node('li'), open = button('', () => { expandQueue(false); if ($('queueToggle').offsetWidth) $('queueToggle').focus(); selectJob(job.id); });
      open.setAttribute('aria-current', String(job.id === state.selectedId));
      const line = node('div', null, 'spread');
      line.append(node('strong', job.studentId), statusBadge(job)); open.title = job.id;
      open.append(line, node('span', job.caller + ' · ' + date(job.createdAt), 'muted'), node('div', job.id, 'mono'),
        node('div', '错题 ' + job.mistakeCount + ' · 已确认 ' + job.confirmedCount, 'muted'));
      const remove = button('删除任务', () => deleteExtraction(job), 'danger delete-task');
      remove.setAttribute('aria-label', '删除任务 ' + job.id);
      remove.disabled = state.busy;
      li.append(open, remove); $('jobs').append(li);
    });
  }
  function showCleanup(receipt) {
    const states = { Pending:'任务已移除，文件正在清理', Failed:'部分文件清理失败，可重试', Completed:'清理完成' };
    $('cleanupStatus').hidden = false;
    $('cleanupMessage').textContent = receipt.jobId + '：' + (states[receipt.status] || receipt.status) + '。删除错题 ' +
      receipt.deletedMistakes + ' 道，保留已确认题 ' + receipt.retainedConfirmed + ' 道。';
    $('retryCleanup').hidden = receipt.status !== 'Failed';
  }
  async function deleteExtraction(job, retry = false) {
    if (state.busy) return;
    if (!window.confirm(retry ? '重试清理任务 ' + job.id + ' 的剩余文件？' :
      '删除试卷任务 ' + job.id + '？当前已确认的错题会保留。')) return;
    cleanupJobId = job.id;
    state.busy = true; $('taskList').inert = true; renderList(); stopPolling();
    $('checkCleanup').disabled = true; $('retryCleanup').disabled = true;
    try {
      showCleanup((await write('DELETE', jobUrl(job.id))).data);
    } catch (error) {
      $('cleanupStatus').hidden = false; $('retryCleanup').hidden = false;
      $('cleanupMessage').textContent = '未确认清理结果：' + error.message + '。请先查询状态。';
    } finally {
      state.busy = false; $('taskList').inert = false; $('checkCleanup').disabled = false; $('retryCleanup').disabled = false;
      await loadList(false);
    }
  }
  $('checkCleanup').onclick = async () => {
    if (!cleanupJobId || state.busy) return;
    const id = cleanupJobId;
    try { const body = await request(jobUrl(id) + '/deletion'); if (id === cleanupJobId) showCleanup(body.data); }
    catch (error) { if (id === cleanupJobId) $('cleanupMessage').textContent = '无法确认清理状态：' + error.message; }
  };
  $('retryCleanup').onclick = () => { if (cleanupJobId) deleteExtraction({ id:cleanupJobId }, true); };
  function expandQueue(open) {
    $('queueToggle').setAttribute('aria-expanded', String(open));
    $('queueToggle').textContent = open ? '收起任务列表' : '查看任务列表';
  }
  $('queueToggle').onclick = () => expandQueue($('queueToggle').getAttribute('aria-expanded') !== 'true');
  $('previous').onclick = () => { if (state.page > 1) { state.page--; loadList(); } };
  $('next').onclick = () => { state.page++; loadList(); };
  function stopPolling() { clearTimeout(state.pollTimer); state.pollTimer = null; state.pollEpoch++; state.polling = false; }
  function pollLabel() {
    if (!state.job || !isActive(state.job)) return '后台处理已结束。';
    if (document.hidden) return '页面在后台，轮询已暂停。返回后可手动继续。';
    return state.polling ? '仅查询状态，每 5 秒一次，最多 60 次；已查询 ' + state.pollCount + ' 次。' : '自动查询已停止。可明确检查状态并继续查询，不会重提任务。';
  }
  function startPolling() {
    stopPolling(); state.pollCount = 0;
    if (!state.job || !isActive(state.job) || document.hidden) return;
    state.polling = true; const epoch = state.pollEpoch, id = state.selectedId;
    const tick = async function () {
      if (epoch !== state.pollEpoch || id !== state.selectedId || document.hidden || !state.authenticated) return;
      if (state.pollCount >= MAX_POLLS) { state.polling = false; renderPollLabel(); return; }
      state.pollCount++;
      try {
        const body = await request(jobUrl(id));
        if (epoch !== state.pollEpoch || id !== state.selectedId) return;
        acceptJob(body.data); renderJob();
        if (!isActive(body.data)) { state.polling = false; renderPollLabel(); loadList(false); return; }
        state.pollTimer = setTimeout(tick, 5000);
      } catch (error) {
        if (epoch !== state.pollEpoch) return;
        state.polling = false; renderPollLabel(); notice('message', '状态查询已暂停：' + error.message + '。请手动检查，不会重放写入。', 'error');
      }
    };
    state.pollTimer = setTimeout(tick, 5000); renderPollLabel();
  }
  function renderPollLabel() { if ($('pollLabel')) $('pollLabel').textContent = pollLabel(); }
  document.addEventListener('visibilitychange', () => { if (document.hidden) { stopPolling(); renderPollLabel(); } });
  async function selectJob(id) {
    if (state.busy) { notice('message', '写入尚未结束，请等待结果后再切换任务。', 'warning'); return; }
    stopPolling(); state.section = '判题结果'; state.questionId = null; state.job = null; state.selectedId = id; renderList(); const epoch = ++state.loading;
    $('detail').replaceChildren(node('h2', '任务详情'), node('p', '读取任务中…', 'muted'));
    try {
      const body = await request(jobUrl(id));
      if (epoch !== state.loading || id !== state.selectedId) return;
      if (state.filter && body.data.studentId !== state.filter) {
        state.selectedId = null; renderList(); expandQueue(true);
        $('detail').replaceChildren(node('p', '此任务与当前选择的学生不匹配。', 'notice warning'));
        return;
      }
      acceptJob(body.data); renderJob(); startPolling();
    } catch (error) { if (epoch === state.loading) $('detail').append(node('p', '读取失败：' + error.message, 'notice error'), button('重新读取此任务', () => selectJob(id))); }
  }
  function acceptJob(job) {
    state.job = job;
    const retry = state.retryKeys.get(job.id);
    if (retry && (job.attempt > retry.attempt || job.status !== 'Failed')) state.retryKeys.delete(job.id);
    state.list = state.list.map(item => item.id === job.id ? { ...item, status:job.status } : item); renderList();
  }
  async function refreshCurrent(continuePolling) {
    const id = state.selectedId; if (!id || state.busy) return;
    const epoch = ++state.loading;
    try {
      const body = await request(jobUrl(id)); if (id !== state.selectedId || epoch !== state.loading || state.busy) return;
      acceptJob(body.data); renderJob(); if (continuePolling) startPolling();
    } catch (error) { notice('message', '读取最新任务失败：' + error.message, 'error'); }
  }
  function sourceName(id) {
    const index = state.job.sources.findIndex(source => source.id === id);
    return index < 0 ? '未知来源 ' + id : '原图 ' + (index + 1);
  }
  function printedLabel(question) { return question.questionNumber == null ? '未知' : question.questionNumber; }
  function groupLabel(question, index) { return '列表第 ' + (index + 1) + ' 组 · 印刷题号：' + printedLabel(question) + ' · UUID ' + question.id; }
  function statusBadge(job) {
    return node('span', statusNames[job.status] || job.status, 'pill ' + job.status);
  }
  function renderJob() {
    const job = state.job, root = $('detail');
    root.replaceChildren();
    $('taskList').inert = state.busy;
    if (!job) {
      root.append(node('p', '本页没有入库任务。', 'empty'));
      return;
    }
    const head = node('div', null, 'task-head'), title = node('div', null, 'row'), bar = node('div', null, 'spread');
    title.append(node('h2', job.studentId), statusBadge(job));
    const actions = node('div', null, 'row');
    actions.append(button(isActive(job) ? '检查状态并继续轮询' : '查询最新状态', () => refreshCurrent(true)));
    if (isActive(job)) actions.append(button('暂停轮询', () => { stopPolling(); renderPollLabel(); }));
    bar.append(title, actions); head.append(bar, node('p', job.grade + ' 年级 · ' + date(job.createdAt) + ' 创建 · 当前版本 v' + job.version, 'muted'));
    if (isActive(job)) { const label = node('p', pollLabel(), 'muted'); label.id = 'pollLabel'; head.append(label); }
    if (job.status === 'Failed') {
      const retry = button(state.retryKeys.has(job.id) ? '明确重发同一重试键' : '重试失败任务', retryJob);
      retry.disabled = job.attempt >= 5;
      head.append(node('p', '失败原因：' + (job.errorCode || '原因未知') + ' · 已尝试 ' + job.attempt + ' / 5 次', 'notice error'), retry);
    }
    if (job.status === 'Succeeded')
      head.append(analysisEnabled ? hintPanel(job) : node('p', '当前部署未启用 AI 分析，可继续查阅已保存的结果。', 'muted'));
    root.append(head);
    const tabs = node('div', null, 'tabs');
    for (const [name, suffix] of [['判题结果',''],['保留原图',' · ' + job.sources.length],['版本历史',' · ' + job.versions.length],['任务信息','']]) {
      const control = button(name + suffix, () => { state.section = name; renderJob(); });
      control.setAttribute('aria-pressed', String(name === state.section)); tabs.append(control);
    }
    root.append(tabs);
    const body = node('div', null, 'section-body');
    switch (state.section) {
      case '保留原图': renderSources(body, job); break;
      case '版本历史': renderHistory(body); break;
      case '任务信息':
        body.append(node('h3', '任务信息'), node('p', job.id, 'mono'), node('p', '最近更新：' + date(job.updatedAt) + ' · 第 ' + job.attempt + ' 次尝试', 'muted'));
        break;
      default:
        if (job.version > 0 || job.status === 'Failed') {
          const selected = job.questions.find(view => view.question.id === state.questionId) || job.questions[0];
          if (selected) {
            const picker = node('div', null, 'question-nav');
            job.questions.forEach(({question}, index) => {
              const label = question.questionNumber ? '题号 ' + question.questionNumber : '第 ' + (index + 1) + ' 组';
              const pick = button(label + ' · ' + outcomeNames[question.outcome], () => { state.questionId = question.id; renderJob(); });
              pick.title = groupLabel(question, index);
              pick.setAttribute('aria-pressed', String(question.id === selected.question.id)); picker.append(pick);
            });
            root.append(picker);
          }
          if (selected) renderQuestion(body, selected, job.questions.indexOf(selected), job.version);
          else body.append(node('p', '当前没有识别到题目。', 'empty'));
        } else body.append(node('p', '任务完成后会在这里显示题目、作答和判定证据。', 'empty'));
    }
    root.append(body);
    const selectedChip = root.querySelector('.question-nav button[aria-pressed=true]');
    if (selectedChip) {
      const strip = selectedChip.parentElement;
      strip.scrollLeft += selectedChip.getBoundingClientRect().left - strip.getBoundingClientRect().left - strip.clientWidth / 2 + selectedChip.offsetWidth / 2;
    }
    root.inert = state.busy;
  }
  function renderSources(root, job) {
    const list = node('div', null, 'source-list');
    job.sources.forEach((source, index) => {
      const title = '来源页 ' + (index + 1);
      const figure = node('figure'), link = button('', () => openImagePreview(source.links, title), 'preview-trigger'), image = node('img');
      image.src = source.links.thumbnailUrl; image.loading = 'lazy'; image.alt = '放大' + title;
      link.append(image); figure.append(link, node('figcaption', '原图 ' + (index + 1) + ' · ' + source.width + ' × ' + source.height + ' · EXIF ' + (source.orientation || 1)), node('div', source.id, 'mono'));
      list.append(figure);
    });
    root.append(job.sources.length ? list : node('p', '暂无保留原图。', 'empty'));
  }
  async function retryJob() {
    const job = state.job; if (state.busy || job.status !== 'Failed' || job.attempt >= 5) return;
    if (!confirm('明确重试本任务？将使用稳定请求键，不自动重放；已有历史仍保留。')) return;
    const retry = state.retryKeys.get(job.id) || { requestKey:uuid(), attempt:job.attempt };
    const key = retry.requestKey; state.retryKeys.set(job.id, retry); state.busy = true; renderJob();
    try {
      const body = await write('POST', jobUrl(job.id) + '/retry', { requestKey:key });
      state.retryKeys.delete(job.id); acceptJob(body.data); notice('message', '重试已接受，请求键：' + key + '。');
    } catch (error) { notice('message', '重试未确认：' + error.message + '。请求键保留为 ' + key + '，请先查询当前状态；仅再次明确点击才重发。', 'error'); }
    finally { state.busy = false; renderJob(); startPolling(); }
  }
  function renderQuestion(root, view, index, version) {
    const q = view.question, article = node('article', null, 'question');
    const heading = node('div', null, 'spread'), title = node('div', null, 'row');
    title.append(node('h2', '印刷题号 ' + printedLabel(q)), node('span', outcomeNames[q.outcome], 'pill ' + q.outcome));
    heading.append(title);
    article.append(heading, node('p', '第 ' + (index + 1) + ' 组 · 学科代码 ' + q.subject, 'muted'));
    const evidence = node('div', null, 'evidence'), crops = node('div', null, 'crops'), text = node('div');
    crops.append(node('h4', '原图证据'));
    if (!view.images.length) crops.append(node('p', '此版本没有题图。', 'muted'));
    const identifiers = node('details');
    identifiers.append(node('summary', '关联错题与区域坐标'), node('div', '题目 UUID：' + q.id, 'mono'),
      node('p', view.itemDeleted ? '关联错题已删除。' : view.itemId ? '关联错题：' + view.itemId : '未创建错题记录。', 'muted'));
    q.regions.forEach((region, i) => identifiers.append(node('div', '第 ' + (i + 1) + ' 部分 · ' + region.sourceId + ' · [' + [region.x0,region.y0,region.x1,region.y1].join(', ') + ']', 'mono')));
    view.images.forEach((crop, i) => {
      const title = '第 ' + (i + 1) + ' 部分的 v' + version + ' 裁图';
      const figure = node('figure'), link = button('', () => openImagePreview(crop.links, title), 'preview-trigger'), image = node('img'), caption = node('figcaption', null, 'spread');
      image.src = crop.links.displayUrl; image.alt = '放大' + title; image.loading = 'lazy';
      link.append(image);
      const source = state.job.sources.find(item => item.id === crop.sourceId);
      caption.append(node('span', sourceName(crop.sourceId) + ' · 第 ' + (i + 1) + ' 部分'));
      if (source) caption.append(button('预览来源页', () => openImagePreview(source.links, sourceName(source.id))));
      figure.append(link, caption); crops.append(figure); identifiers.append(node('div', crop.path, 'mono'));
    });
    const answers = node('div', null, 'answers');
    for (const [label, value] of [['学生实际作答', q.studentAnswer], ['参考答案', q.referenceAnswer]]) {
      const box = node('div'); box.append(node('h4', label), node('strong', value || '未记录', 'read-text')); answers.append(box);
    }
    text.append(node('h4', '题干'), node('p', q.statement, 'read-text'), answers,
      node('h4', '判断证据'), node('p', q.evidence || '未记录', 'read-text'), node('h4', '解题过程'), node('p', q.explanation || '未记录', 'read-text'));
    evidence.append(crops, text); article.append(evidence, identifiers); root.append(article);
    if (analysisEnabled && state.job.status === 'Succeeded' && view.itemId && !view.itemDeleted)
      addPendingHint(article, state.job, view);
  }
  const hintRequests = new Map();
  async function addPendingHint(article, job, view) {
    try {
      const {data} = await request('/admin/api/mistakes/' + view.itemId);
      if (article.isConnected && data.reviewStatus === 1) article.querySelector('.spread').after(hintPanel(job, view));
    } catch (error) {
      if (article.isConnected && error.status !== 401 && error.status !== 404)
        article.prepend(node('p', '审核状态读取失败，可点“查询最新状态”重试。', 'notice warning'));
    }
  }
  function hintPanel(job, view) {
    const panel = node('details', null, 'hint'), form = node('form');
    const title = view ? '修改这道题' : '重新分析';
    const label = node('label', view ? '希望 AI 怎样调整这道题？' : '希望 AI 结合哪些信息重新分析这次上传？');
    const input = node('textarea'), submit = node('button', view ? '调整题目' : '开始分析', 'primary');
    const status = node('p');
    status.setAttribute('role', 'status');
    input.maxLength = 2000; input.required = true;
    input.placeholder = view ? '例如：解答延续到第二页，请补上最后一行。' : '例如：第二页下方还有一道应用题，请重新核对。';
    const url = jobUrl(job.id) + (view ? '/questions/' + view.question.id + '/adjust' : '/reanalyze');
    const previous = hintRequests.get(url);
    if (previous?.expectedVersion === job.version) input.value = previous.instruction;
    label.append(input); form.append(label, submit, status); panel.append(node('summary', title), form);
    form.onsubmit = async event => {
      event.preventDefault();
      const instruction = input.value.trim();
      if (state.busy || !instruction) { if (!instruction) { status.textContent = '请填写提示后再提交。'; input.focus(); } return; }
      let payload = hintRequests.get(url);
      if (!payload || payload.expectedVersion !== job.version || payload.instruction !== instruction) {
        payload = {requestKey:uuid(), expectedVersion:job.version, instruction,
          ...(view ? {itemId:view.itemId} : {allowedSubjects:[1,2,3,4,5,6,7,8,9]})};
        hintRequests.set(url, payload);
      }
      state.loading++; state.busy = true; $('detail').inert = true; $('taskList').inert = true;
      status.textContent = 'AI 正在分析…';
      let accepted = false;
      try {
        const result = await write('POST', url, payload, 31 * 60 * 1000);
        accepted = true;
        const {data} = await request(jobUrl(job.id));
        hintRequests.delete(url); acceptJob(data); renderJob();
        notice('message', '分析完成。' + (result.data.version === job.version ? '题目没有变化。' : '当前版本 v' + data.version + '。'));
      } catch (error) {
        if (accepted || error.status === 409) {
          submit.disabled = true;
          status.textContent = accepted ? '分析已完成，读取结果失败。请点“查询最新状态”。' : '任务版本或审核状态已变化，请点“查询最新状态”后核对。';
        } else if (error.message === 'clarification_required' || error.message === 'adjustment_out_of_scope') {
          status.textContent = '请具体说明是哪一页、哪一道题需要调整，再提交提示。';
        } else {
          status.textContent = '分析请求未完成：' + error.message + '。可查询最新状态或重试。';
        }
      } finally {
        state.busy = false; $('detail').inert = false; $('taskList').inert = false;
      }
      if (accepted && state.authenticated) await loadList(false, true);
    };
    return panel;
  }


  function renderHistory(root) {
    const history = node('details'); history.open = true; history.append(node('summary', '版本回执（' + state.job.versions.length + '）'));
    const list = node('ol', null, 'history-list');
    [...state.job.versions].sort((left, right) => right.version - left.version).forEach(version => {
      const li = node('li'); li.append(node('strong', 'v' + version.version + (version.version === state.job.version ? ' · 当前' : ' · 旧框和裁图已退役')), node('div', date(version.createdAt) + ' · ' + version.actor + ' · 模型 ' + version.model, 'muted'), node('p', version.reason || '未记录原因'), node('div', '请求键：' + version.requestKey, 'mono')); list.append(li);
    }); history.append(list);
    root.append(history);
  }
  const authErrors = { signInFailed:'登录失败，请重新登录。', notAdmin:'当前账户没有管理员权限。', identityUnavailable:'无法连接身份服务，请稍后重试。' };
  const authError = new URLSearchParams(location.search).get('authError'); if (authError) notice('message', authErrors[authError] || '登录失败。', 'error');
  checkSession();
})();
</script>
</body>
</html>
""";
}
