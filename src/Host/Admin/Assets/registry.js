(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const mistakes = document.body.dataset.registry === 'mistakes';
  const peerPath = mistakes ? '/admin' : '/admin/mistakes';
  const peerLink = document.querySelector('nav a[href="' + peerPath + '"]');
  const api = '/admin/api/' + (mistakes ? 'mistakes' : 'extractions');
  const auth = '/admin/auth/oidc';
  const locationQuery = new URLSearchParams(location.search);
  const statuses = { Staging:'校验中', AwaitingStart:'待开始分析', Queued:'排队中', Running:'识别中', Succeeded:'已完成', Archived:'已归档', Failed:'失败' };
  const reviews = ['未标记','待审核','已确认','已退回'];
  let student = (locationQuery.get('studentId') || '').slice(0,36);
  let page = Math.max(1, Math.min(100000, Number.parseInt(locationQuery.get('page'),10) || 1));
  let listEpoch = 0, detailEpoch = 0, target = null, writing = false;

  function el(tag, text, className) {
    const node = document.createElement(tag);
    if (text != null) node.textContent = text;
    if (className) node.className = className;
    return node;
  }
  function action(text, run, className) {
    const button = el('button', text, className);
    button.type = 'button'; button.onclick = run;
    return button;
  }
  function notice(text, error = false) {
    $('notice').replaceChildren(document.createTextNode(text));
    $('notice').className = error ? 'notice error' : 'notice';
    $('notice').hidden = !text;
  }
  function showLogin(message, configured = true) {
    listEpoch++; detailEpoch++;
    document.querySelectorAll('dialog[open]').forEach(dialog => dialog.close());
    $('rows').replaceChildren(); $('detail-body').replaceChildren();
    $('registry').hidden = true; $('login').hidden = false; $('logout').hidden = true; $('who').textContent = '';
    $('signin').hidden = !configured; $('login-help').textContent = message;
    $('signin').href = auth + '/start?' + new URLSearchParams({returnUrl:location.pathname + listQuery(false)});
  }
  async function request(url, options) {
    const response = await fetch(url, { credentials:'same-origin', cache:'no-store', redirect:'error',
      signal:AbortSignal.timeout(30000), ...options });
    if (response.status === 401) showLogin('请登录管理员账户后继续。');
    const body = (response.headers.get('Content-Type') || '').includes('application/json') ? await response.json() : null;
    if (!response.ok || !body || body.success === false) {
      const error = new Error(body?.message || body?.errorCode || (response.status === 404 ? '记录已不存在。' : '请求失败（' + response.status + '）'));
      error.status = response.status; throw error;
    }
    return body;
  }
  async function write(method, url) {
    const {token} = await request(auth + '/csrf');
    if (!token) throw new Error('未取得操作凭证，请刷新后重试。');
    return request(url, {method, headers:{'X-CSRF-TOKEN':token}});
  }
  function listQuery(includeFirst = true) {
    const q = new URLSearchParams();
    if (student) q.set('studentId', student);
    if (includeFirst || page > 1) q.set('page', page);
    return q.size ? '?' + q : '';
  }
  function date(value) {
    return value ? new Intl.DateTimeFormat('zh-CN',{dateStyle:'medium',timeStyle:'short'}).format(new Date(value)) : '—';
  }
  function pill(record) {
    const label = mistakes ? reviews[record.reviewStatus] : statuses[record.status];
    const color = mistakes ? ['','Queued','Succeeded','Failed'][record.reviewStatus] : record.status;
    return el('span',label || '未知','pill ' + (color || ''));
  }
  function row(record) {
    const tr = el('tr'), first = tr.insertCell();
    const title = mistakes ? record.statement || (record.sourceKind === 'legacy' ? '历史错题' : '试卷错题') : record.studentId;
    if (mistakes) {
      const open = action(title, () => openDetail(record), 'record-title mistake-title');
      open.setAttribute('aria-haspopup', 'dialog');
      tr.className = 'mistake-row';
      tr.onclick = event => {
        if (event.target.closest('button') || window.getSelection()?.type === 'Range') return;
        open.focus({preventScroll:true});
        openDetail(record);
      };
      first.append(open);
    } else {
      first.append(el('span',title,'record-title'));
    }
    const shortId = el('span',record.id.slice(0,8),'record-id');
    shortId.title = record.id; first.append(shortId);
    tr.insertCell().textContent = mistakes ? record.studentId : record.caller;
    tr.insertCell().append(pill(record));
    if (!mistakes) tr.insertCell().textContent = record.mistakeCount + ' / ' + record.confirmedCount;
    tr.insertCell().textContent = date(record.createdAt);
    const cell = tr.insertCell(); cell.className = 'actions';
    if (!mistakes) {
      const link = el('a','详情');
      link.href = '/admin' + listQuery() + '&job=' + encodeURIComponent(record.id);
      cell.append(link);
    }
    cell.append(action('删除',() => confirmDelete(record),'danger'));
    return tr;
  }
  async function load() {
    const epoch = ++listEpoch;
    history.replaceState(null,'',location.pathname + listQuery(false));
    peerLink.href = peerPath + (student ? '?' + new URLSearchParams({studentId:student}) : '');
    $('prev').disabled = true; $('next').disabled = true;
    $('page').textContent = '第 ' + page + ' 页'; $('count').textContent = '';
    $('rows').replaceChildren(); $('state').hidden = false; $('state').textContent = '正在读取…';
    if (!student) { $('state').textContent = '请选择学生或输入完整学生 ID。'; return; }
    try {
      const {data} = await request(api + (mistakes ? '' : '/summary') + listQuery());
      if (epoch !== listEpoch) return;
      if (!data.items.length && page > 1) {
        page = 1; await load(); return;
      }
      $('rows').replaceChildren(...data.items.map(row));
      $('state').hidden = data.items.length > 0;
      $('state').textContent = student ? '没有找到该学生的记录，请核对学生 ID。' : '暂无' + (mistakes ? '错题记录。' : '上传任务。');
      $('prev').disabled = page === 1; $('next').disabled = !data.nextPage;
      $('count').textContent = '本页 ' + data.items.length + ' 条';
    } catch (error) {
      if (epoch !== listEpoch) return;
      $('prev').disabled = page === 1;
      $('state').replaceChildren('读取失败：' + error.message, action('重试',load));
    }
  }
  function renderDetail(item) {
    const root = $('detail-body'), meta = el('dl');
    const fields = [['学生 ID',item.studentId],['错题 ID',item.id],['审核状态',reviews[item.reviewStatus]],
      ['来源',item.sourceKind === 'extraction' ? '试卷提取' : '历史导入'],['上传编号',item.sourceUploadId],
      ['学科代码',item.subject],['年级',item.grade],['入库时间',date(item.createdAt)]];
    if (item.reviewerId) fields.push(['审核人',item.reviewerId],['审核时间',date(item.reviewedAt)]);
    for (const [key,value] of fields) meta.append(el('dt',key),el('dd',value || '—'));
    root.replaceChildren(el('p', item.studentId + ' · ' + (reviews[item.reviewStatus] || '未知'), 'muted'));
    const content = item.content;
    for (const [label,text] of [['题干',content.statement],['学生作答',content.studentAnswer],
      ['参考答案',content.referenceAnswer],['解析',content.explanation],['判题依据',content.evidence],
      ['知识点',content.knowledgePoints.join('、')],['错因',item.rootCause]]) {
      if (text) root.append(el('h3',label),el('p',text));
    }
    if (!content.statement) root.append(el('p','此记录没有可展示的题干文字。','muted'));
    for (const [index,image] of content.images.entries()) {
      const title = '题图 ' + (index + 1);
      const button = action('', () => openImagePreview(image, title), 'mistake-image');
      const img = el('img');
      img.alt = title; img.loading = 'lazy'; img.src = image.displayUrl;
      button.append(img, el('span', '查看原图 · ' + title));
      root.append(button);
    }
    const metadata = el('details');
    metadata.append(el('summary','记录信息'),meta);
    root.append(metadata);
  }
  async function openDetail(record) {
    const epoch = ++detailEpoch;
    $('detail-body').textContent = '正在读取错题…'; $('detail-delete').hidden = true;
    if (!$('detail').open) $('detail').showModal();
    try {
      const {data} = await request(api + '/' + record.id);
      if (epoch !== detailEpoch || !$('detail').open) return;
      renderDetail(data); $('detail-delete').hidden = false; $('detail-delete').onclick = () => confirmDelete(record);
    } catch (error) {
      if (epoch === detailEpoch) $('detail-body').replaceChildren('详情读取失败：' + error.message,action('重试',() => openDetail(record)));
    }
  }
  function confirmDelete(record) {
    target = record;
    $('delete-title').textContent = mistakes ? '删除这道错题？' : '删除这个上传任务？';
    $('delete-target').textContent = '学生 ' + record.studentId + ' · ' + record.id;
    $('delete-help').textContent = mistakes ? '错题及其处理日志会永久删除。' : '任务和未确认的关联错题将被删除。已确认的错题会保留，文件清理进度可在删除后查询。';
    $('delete-error').hidden = true; $('confirm').showModal();
  }
  function receipt(data) {
    const status = {Completed:'文件清理完成',Pending:'正在清理文件',Failed:'文件清理待重试'};
    notice('任务已删除，移除 ' + data.deletedMistakes + ' 道错题，保留 ' + data.retainedConfirmed + ' 道已确认错题。' + (status[data.status] || ''));
    if (data.status !== 'Completed') {
      const check = action('查询清理进度', async () => {
        check.disabled = true;
        try { receipt((await request(api + '/' + data.jobId + '/deletion')).data); }
        catch (error) { check.after(el('span',' 查询失败：' + error.message)); }
        finally { check.disabled = false; }
      });
      $('notice').append(' ',check);
      if (data.status === 'Failed') $('notice').append(' ',action('重试文件清理',async event => {
        const button = event.currentTarget; button.disabled = true;
        try { receipt((await write('DELETE',api + '/' + data.jobId)).data); }
        catch (error) { button.after(el('span',' 清理失败：' + error.message)); }
        finally { button.disabled = false; }
      }));
    }
  }
  $('commit').onclick = async () => {
    if (writing || !target) return;
    const id = target.id; writing = true;
    const buttons = $('confirm').querySelectorAll('button'); buttons.forEach(button => button.disabled = true);
    try {
      const result = await write('DELETE', api + '/' + id);
      $('confirm').close(); if ($('detail').open) $('detail').close();
      if (mistakes) notice('已删除错题 ' + id + '。'); else receipt(result.data);
      await load();
    } catch (error) {
      $('delete-error').textContent = '删除结果未确认：' + error.message + ' 可关闭后重新查询。'; $('delete-error').hidden = false;
    } finally { writing = false; buttons.forEach(button => button.disabled = false); }
  };
  $('confirm').oncancel = event => { if (writing) event.preventDefault(); };
  $('detail').onclose = () => { detailEpoch++; $('detail-body').replaceChildren(); };
  document.querySelectorAll('[data-close]').forEach(button => button.onclick = () => button.closest('dialog').close());
  setupStudentPicker(student, request, id => { student = id; page = 1; load(); });
  $('prev').onclick = () => { page--; load(); }; $('next').onclick = () => { page++; load(); };
  $('logout').onclick = async () => {
    $('logout').disabled = true;
    try { const result = await write('POST',auth + '/logout'); location.assign(result.logoutUrl || '/admin?authResult=localOnly'); }
    catch (error) { notice('退出失败：' + error.message,true); $('logout').disabled = false; }
  };
  async function init() {
    const errors = {notAdmin:'当前账户没有管理员权限。',signInFailed:'登录失败，请重试。',identityUnavailable:'暂时无法连接身份服务。'};
    if (locationQuery.has('authError')) notice(errors[locationQuery.get('authError')] || errors.signInFailed,true);
    if (locationQuery.get('authResult') === 'signedOut') notice('已退出统一登录。');
    if (locationQuery.get('authResult') === 'localOnly') notice('已退出本应用。身份提供方的会话可能仍然有效。');
    try {
      const {data} = await request(auth + '/session');
      if (!data.authenticated) { showLogin('请登录管理员账户后继续。'); return; }
      $('who').textContent = data.username || '管理员'; $('logout').hidden = false; $('registry').hidden = false;
      await load();
    } catch (error) {
      if (error.status === 401) return;
      showLogin(error.status === 503 ? '尚未配置统一身份服务，请检查 Emenda:Admin:Oidc。' : '无法读取会话，请刷新重试。',error.status !== 503);
    }
  }
  window.addEventListener('pageshow', event => { if (event.persisted) init(); });
  init();
})();
