// 我的跟进：渲染桌面端推送的跟进中心状态，并把操作发回桌面端。
let state = null, filter = 'promised', menuTask = null, editing = null;
let menuRevision = 0, menuHabit = null, menuAnchor = null, sheetAnchor = null;
const completing = new Set();
let companionIds = new Set(), companionScroll = false, companionTimer;
const call = (method, args) => bridge.call(method, args).catch(e => { toast(e.message, null, 'error'); throw e; });
const op = (id, name, extra) => call('followup', { id, op: name, ...extra });

/* ---------- render ---------- */
function render(s) {
  state = s;
  window.__renders = (window.__renders || 0) + 1;
  if (editing) return; // keep an inline edit stable; the next push after saving re-renders
  $$('[data-date]').forEach(el => el.textContent = s.dates?.[el.dataset.date] || '');
  renderNext(s.schedule);
  renderLists(s);
}

function renderNext(n) {
  if (!$('#nextBody')) return;
  $('#nextBody').innerHTML = n ? `<b>${esc(n.title)}</b><small class="num">${esc(n.when)}</small>${n.detail ? `<div class="note" style="margin-top:4px">${esc(n.detail)}</div>` : ''}`
    : `<small>还没有安排。可以在会前回顾里安排下一场会。</small>`;
}

const taskFilter = t => t.state === 'suggested' || t.historyState === 'dismissed' ? 'review' : t.direction || 'promised';
const deadlineGroups = [['late', '已逾期'], ['today', '今天'], ['week', '本周'], ['later', '以后'], ['none', '无期限']];

function renderLists(s) {
  const g = s.groups, lists = $('#lists');
  if (completing.size) return;
  if (companionScroll) {
    const targets = [...g.open, ...g.suggested, ...g.history].filter(t => companionIds.has(t.id));
    if (targets.length && !targets.some(t => taskFilter(t) === filter)) chooseFilter(taskFilter(targets[0]));
  }
  if (!s.hasSelf) {
    lists.innerHTML = `<div class="empty"><img class="empty-pip" src="AppIconSmall.png" alt="" width="40" height="40"><b>先选择本人的人物档案</b><button class="btn text sm" data-section="profile">打开人物档案</button></div>`;
    return;
  }
  const section = (title, items, renderer, key = '') => {
    if (!items.length) return '';
    const rows = items.map(renderer).join('');
    const reminder = (key === 'late' || key === 'today') && items.find(t => t.reminderTime);
    const pip = reminder ? `<div class="reminder-heading"><img src="pip/remind-40.png" alt="" width="24" height="24"><p>${esc(reminder.reminderTime)}</p></div>` : '';
    return key === 'history'
      ? `<section class="group"><details><summary>${icon('chev')}${title}</summary>${rows}</details></section>`
      : `<section class="group" data-group="${key}"><header><h3>${title}</h3>${pip}</header>${rows}</section>`;
  };
  const open = g.open.filter(t => taskFilter(t) === filter);
  const sections = filter === 'review'
    ? section('会议中提到的跟进', g.suggested, row, 'suggested') + section('进展更新', g.updates, updateRow, 'updates')
    : groupMode === 'project' ? projectSections(open, section)
    : deadlineGroups.map(([key, title]) => section(title, open.filter(t => t.deadlineGroup === key), row, key)).join('');
  const historyOpen = $('.group details', lists)?.open;
  lists.innerHTML = (sections || `<div class="empty"><img class="empty-pip" src="AppIconSmall.png" alt="" width="40" height="40"><b>${filter === 'review' ? '暂无待确认的跟进' : '暂无进行中的跟进'}</b></div>`)
    + section(filter === 'review' ? '已忽略' : '已完成与归档', g.history.filter(t => taskFilter(t) === filter), row, 'history');
  if (historyOpen && $('.group details', lists)) $('.group details', lists).open = true;
  highlightCompanionTasks();
  enterList(lists, '.fu');
}

function highlightCompanionTasks() {
  if (!companionIds.size) return;
  const matches = $$('.fu[data-id]:not([data-update])').filter(row => companionIds.has(row.dataset.id));
  matches.forEach(row => row.classList.add('companion-focus'));
  if (!companionScroll || !matches.length) return;
  companionScroll = false;
  const first = matches[0];
  if (first.closest('details')) first.closest('details').open = true;
  first.scrollIntoView({ block: 'center' });
  clearTimeout(companionTimer);
  companionTimer = setTimeout(() => {
    companionIds = new Set();
    $$('.fu.companion-focus').forEach(row => row.classList.remove('companion-focus'));
  }, 8000);
}

function linkedText(text, links) {
  let html = '', end = 0;
  for (const link of links || []) {
    if (link.start < end || link.length < 1 || link.start + link.length > text.length) continue;
    html += esc(text.slice(end, link.start));
    end = link.start + link.length;
    html += `<span class="linked-name" title="原文写法：${esc(link.original)}">${esc(text.slice(link.start, end))}</span>`;
  }
  return html + esc(text.slice(end));
}

function row(t) {
  const ro = state.readOnly, sug = t.state === 'suggested', hist = t.state === 'history';
  const circle = ro ? `<span class="circle" aria-hidden="true"></span>`
    : hist ? `<button class="circle" data-op="restore" title="恢复" aria-label="恢复：${esc(t.title)}"></button>`
    : sug ? `<button class="circle suggest" data-op="accept" title="确认为我的跟进" aria-label="确认：${esc(t.title)}"></button>`
    : `<button class="circle" data-op="complete" title="标记完成" aria-label="完成：${esc(t.title)}"></button>`;
  const meta = sug && t.direction ? [t.direction === 'waiting' ? '<span>等别人的</span>' : '<span>我答应的</span>'] : [];
  if (t.meetingId) meta.push(t.meetingDeleted
    ? '<span>来源会议已删除</span>'
    : `<button data-evidence="0">${esc(t.meetingTitle || '原会议')}</button>`);
  if (t.proposal) meta.push(`<span>${esc(t.proposal)}</span>`);
  (t.review || []).forEach(r => meta.push(`<span class="why" title="${esc(t.reviewFull || '')}">${esc(r)}</span>`));
  if (hist) meta.push(`<span>${esc(t.historyLabel || '')}</span>`);
  meta.push(`<span class="row-actions"><button type="button" class="icon-btn timeline-trigger" data-timeline aria-label="承诺时间线" title="承诺时间线">${icon('clock')}</button><button type="button" class="icon-btn" data-copy aria-label="复制为提醒消息" title="复制为提醒消息">${icon('copy')}</button></span>`);
  const date = hist ? '' : t.due ? `<button class="datebtn ${t.due.tone || ''}" data-date-menu aria-haspopup="true">${icon('cal')}${esc(t.due.label)}</button>`
    : ro ? '' : `<button class="datebtn none" data-date-menu aria-haspopup="menu">${icon('cal')}${sug ? '确认并设期限' : '设期限'}</button>`;
  const right = ro ? date : [
    date,
    sug ? `<button class="btn plain sm" data-op="dismiss">忽略</button>` : '',
    `<span class="row-actions">${sug || hist ? '' : '<button class="btn text sm" data-postpone aria-haspopup="true">推迟</button>'}<button class="icon-btn" data-more aria-haspopup="menu" aria-label="更多操作">${icon('more')}</button></span>`
  ].join('');
  return `<div class="fu${hist ? ' history' : ''}" data-id="${esc(t.id)}">${circle}
    <div><div class="t" data-title>${linkedText(t.title, t.nameLinks?.title)}</div><div class="m">${meta.join('')}</div></div>
    <div class="right">${right}</div></div>`;
}

function updateRow(u) {
  const ro = state.readOnly;
  return `<div class="fu" data-update="${esc(u.id)}" data-id="${esc(u.taskId)}"><span class="circle suggest" aria-hidden="true"></span>
    <div><div class="t">${u.kind === 'complete' ? '可能已经完成：' : '可能需要改期：'}${esc(u.title)}</div>
      <div class="m">${u.proposal ? `<span>${esc(u.proposal)}</span>` : ''}${u.meetingId ? `<button data-evidence="0">${esc(u.meetingTitle || '原会议')}</button>` : ''}</div></div>
    <div class="right">${ro ? '' : `<button class="btn tint sm" data-update-op="apply">${u.kind === 'complete' ? '确认完成' : '确认改期'}</button><button class="btn plain sm" data-update-op="ignore">忽略</button>`}</div></div>`;
}

const find = id => ['open', 'suggested', 'history'].flatMap(k => state.groups[k]).find(t => t.id === id);
const findUpdate = id => state.groups.updates.find(u => u.id === id);

/* ---------- actions ---------- */
async function leaveAnd(row, work) {
  row?.classList.add('leaving');
  try { await work(); } catch { row?.classList.remove('leaving'); }
}

async function completeTask(row, id) {
  completing.add(id);
  row.inert = true;
  row.classList.add('completing');
  try {
    const animation = row.getAnimations().map(a => a.finished.catch(() => {}));
    await Promise.all([op(id, 'complete'), ...animation]);
    toast('已完成', () => op(id, 'reopen'));
  } catch { /* The bridge shows the failure. */ }
  finally { completing.delete(id); renderLists(state); }
}

document.addEventListener('click', async e => {
  const t = e.target;
  if (!t.closest('.menu,[data-date-menu],[data-postpone],[data-more]')) closeMenus();
  const row = t.closest('[data-id]'), id = row?.dataset.id;

  if (t.closest('[data-timeline]') && row) { void openTimeline(id, find(id)?.title); return; }
  if (t.closest('[data-copy]') && row) { await copyReminder(find(id)); return; }
  const ev = t.closest('[data-evidence]');
  if (ev && row) { openSheet(row.dataset.update ? findUpdate(row.dataset.update) : find(id)); return; }
  const section = t.closest('[data-section]');
  if (section) { call('open-section', { name: section.dataset.section }); return; }

  const opBtn = t.closest('[data-op]');
  if (opBtn && row) {
    const task = find(id), name = opBtn.dataset.op;
    if (name === 'complete') { if (!completing.has(id)) await completeTask(row, id); }
    if (name === 'dismiss') await leaveAnd(row, async () => { await op(id, 'dismiss'); toast('已忽略这条建议', () => op(id, 'restore-suggestion')); });
    if (name === 'accept') await leaveAnd(row, async () => { await op(id, 'accept', { direction: task.direction || 'promised', useProposed: true }); toast('已加入我的跟进'); });
    if (name === 'restore') await leaveAnd(row, async () => { await op(id, task.historyState === 'dismissed' ? 'restore-suggestion' : 'reopen'); toast('已恢复'); });
    return;
  }
  const upd = t.closest('[data-update-op]');
  if (upd && row) {
    const u = findUpdate(row.dataset.update), apply = upd.dataset.updateOp === 'apply';
    await leaveAnd(row, async () => { await call('followup-update', { id: u.id, apply }); toast(apply ? '已采用这条更新' : '已忽略这条更新'); });
    return;
  }
  const dateBtn = t.closest('[data-date-menu],[data-postpone]');
  if (dateBtn && row) { openDateMenu(dateBtn, find(id), dateBtn.hasAttribute('data-postpone')); return; }
  const more = t.closest('[data-more]');
  if (more && row) { openMoreMenu(more, find(id)); return; }
});

/* inline title edit: double-click a title */
document.addEventListener('dblclick', e => {
  const title = e.target.closest('[data-title]'), row = title?.closest('[data-id]');
  if (!title || !row || state.readOnly) return;
  const task = find(row.dataset.id); if (!task || task.state !== 'open') return;
  startEdit(title, task);
});
function startEdit(el, task) {
  editing = task.id; el.contentEditable = 'true'; el.focus();
  document.getSelection().selectAllChildren(el);
  const finish = async save => {
    el.contentEditable = 'false'; el.removeEventListener('keydown', key); el.removeEventListener('blur', blur);
    const text = el.textContent.trim(); editing = null;
    if (save && text && text !== task.title) { try { await op(task.id, 'rename', { title: text }); toast('已保存'); } catch { el.textContent = task.title; } }
    else el.textContent = task.title;
    if (state) render(state);
  };
  const key = e => { if (e.key === 'Enter') { e.preventDefault(); finish(true); } if (e.key === 'Escape') { e.preventDefault(); finish(false); } };
  const blur = () => finish(true);
  el.addEventListener('keydown', key); el.addEventListener('blur', blur);
}

/* ---------- menus ---------- */
function place(menu, anchor, focus = true) {
  const r = anchor.getBoundingClientRect();
  menu.inert = false;
  menuAnchor = anchor;
  menu.classList.add('on');
  const h = menu.offsetHeight, w = menu.offsetWidth;
  menu.style.top = (r.bottom + 6 + h > innerHeight ? Math.max(8, r.top - h - 6) : r.bottom + 6) + 'px';
  menu.style.left = Math.max(8, Math.min(innerWidth - w - 8, r.right - w)) + 'px';
  if (focus) $('button:not([hidden])', menu)?.focus();
}
function closeMenus(restore = false) {
  if (restore) menuAnchor?.focus();
  $$('.menu.on').forEach(m => { m.classList.remove('on'); m.inert = true; });
  menuAnchor = null;
  menuTask = menuHabit = null;
  menuRevision++;
}

async function openDateMenu(anchor, task, postpone) {
  if (!task) return;
  closeMenus();
  menuTask = task;
  const menu = $('#dateMenu'), request = menuRevision;
  $('#habitSuggestion').hidden = true;
  $('#dateMenuLabel').textContent = postpone ? '推迟到' : task.state === 'suggested' ? '确认并设置期限' : '设置期限';
  $$('#dateMenu [data-when=eod], #dateMenu [data-when=friday]').forEach(button => button.hidden = postpone);
  $('#dateClear').hidden = postpone || task.state === 'suggested' || !task.due;
  $('#customDate').setAttribute('aria-expanded', 'false');
  $('#customTime').hidden = true;
  $('#dateInput').value = task.dueLocal || '';
  place(menu, anchor);
  if (postpone || state.readOnly || task.state !== 'open') return;
  try {
    const suggestion = await call('reschedule-suggestion', { id: task.id });
    if (!suggestion || request !== menuRevision) return;
    menuHabit = suggestion;
    $('#habitLabel').textContent = suggestion.label;
    $('#habitWhen').textContent = suggestion.when;
    $('#habitSuggestion').hidden = false;
    if (anchor.isConnected) place(menu, anchor, false);
  } catch { /* Other date choices remain available. */ }
}
async function applyDate(payload, label) {
  const task = menuTask; closeMenus(); if (!task) return;
  if (task.state === 'suggested') { await op(task.id, 'accept', { direction: task.direction || 'promised', ...payload }); toast('已加入我的跟进 · ' + label); return; }
  const result = await op(task.id, 'due', payload);
  toast('期限已改为 ' + (result?.label || label), () => op(task.id, 'due', { dueUtc: result?.previousDueUtc ?? null }));
}
$$('#dateMenu [data-when]').forEach(b => b.onclick = () => applyDate({ when: b.dataset.when }, b.firstChild.textContent.trim()));
$('#customDate').onclick = e => {
  const open = $('#customTime').hidden;
  e.currentTarget.setAttribute('aria-expanded', open);
  $('#customTime').hidden = !open;
  if (menuAnchor?.isConnected) place($('#dateMenu'), menuAnchor, false);
  if (open) $('#dateInput').focus();
};
$('#dateApply').onclick = () => { const v = $('#dateInput').value; if (!v) return; applyDate({ local: v }, v.replace('T', ' ')); };
$('#dateClear').onclick = () => applyDate({ clear: true }, '无期限');
$('#habitApply').onclick = () => {
  if (menuHabit) applyDate({ local: menuHabit.local }, menuHabit.when);
};
$('#habitEvidence').onclick = () => {
  if (!menuHabit) return;
  const suggestion = menuHabit;
  closeMenus();
  openSheet({ kind: 'habit', title: suggestion.label, evidence: suggestion.evidence, samples: suggestion.samples });
};

function openMoreMenu(anchor, task) {
  closeMenus();
  menuTask = task;
  const items = [];
  if (task.state === 'open') {
    items.push(['rename', '修改标题', '双击标题']);
    if (task.canSnooze) items.push(['snooze-1h', '1 小时后再提醒'], ['snooze-morning', '明早 9:00 再提醒']);
    if (task.snoozed) items.push(['snooze-clear', '取消延后', esc(task.snoozed)]);
    if (task.hasReminder) items.push([task.muted ? 'unmute' : 'mute', task.muted ? '恢复桌面提醒' : '静音桌面提醒']);
    items.push(['direction', task.direction === 'waiting' ? '改为我答应的' : '改为在等别人']);
    items.push(['-'], ['archive', '归档', '', 'danger']);
  } else if (task.state === 'suggested') {
    items.push(['accept-promised', '确认为我答应的'], ['accept-waiting', '确认为在等别人'], ['-'], ['dismiss', '忽略', '', 'danger']);
  } else items.push(['restore', '恢复']);
  if (task.meetingId && !task.meetingDeleted) items.push(['-'], ['evidence', '查看原话']);
  $('#moreMenu').innerHTML = items.map(([k, label, hint, cls]) => k === '-' ? '<hr>' : `<button role="menuitem" data-m="${k}" class="${cls || ''}">${label}${hint ? `<span>${hint}</span>` : ''}</button>`).join('');
  place($('#moreMenu'), anchor);
}
$('#moreMenu').addEventListener('click', async e => {
  const b = e.target.closest('[data-m]'); if (!b) return;
  const task = menuTask, k = b.dataset.m; closeMenus(); if (!task) return;
  const row = $(`.fu[data-id="${CSS.escape(task.id)}"]`);
  switch (k) {
    case 'rename': startEdit($('[data-title]', row), task); break;
    case 'snooze-1h': case 'snooze-morning': { await op(task.id, 'snooze', { when: k === 'snooze-1h' ? '1h' : 'morning' }); toast('已延后提醒'); break; }
    case 'snooze-clear': await op(task.id, 'snooze', { when: 'clear' }); toast('已取消延后'); break;
    case 'mute': case 'unmute': await op(task.id, 'mute', { muted: k === 'mute' }); toast(k === 'mute' ? '已静音桌面提醒' : '已恢复桌面提醒'); break;
    case 'direction': await op(task.id, 'direction', { direction: task.direction === 'waiting' ? 'promised' : 'waiting' }); toast('已更新'); break;
    case 'archive': await leaveAnd(row, async () => { await op(task.id, 'archive'); toast('已归档', () => op(task.id, 'reopen')); }); break;
    case 'accept-promised': case 'accept-waiting': await leaveAnd(row, async () => { await op(task.id, 'accept', { direction: k === 'accept-waiting' ? 'waiting' : 'promised', useProposed: true }); toast('已加入我的跟进'); }); break;
    case 'dismiss': await leaveAnd(row, async () => { await op(task.id, 'dismiss'); toast('已忽略这条建议', () => op(task.id, 'restore-suggestion')); }); break;
    case 'restore': await op(task.id, task.historyState === 'dismissed' ? 'restore-suggestion' : 'reopen'); toast('已恢复'); break;
    case 'evidence': openSheet(task); break;
  }
});

/* ---------- evidence sheet ---------- */
let sheetRevision = 0;
const timelineEvents = {
  Origin: ['会议承诺', 'quote'], Accepted: ['已确认', 'accept'], Rescheduled: ['已改期', 'cal'],
  Mentioned: ['再次提到', 'mention'], Reminded: ['提醒记录', 'bell'], Completed: ['已完成', 'check'],
  Archived: ['已归档', 'archive'], Reopened: ['重新开启', 'undo']
};

function showSheet(title) {
  if (!$('#sheet').classList.contains('on')) sheetAnchor = document.activeElement;
  $('#sheetTitle').textContent = title;
  $('#sheetBody').scrollTop = 0;
  $('#sheet').inert = false;
  $('#sheet').classList.add('on');
  $('#scrim').classList.add('on');
  $('#page').inert = true;
  $('#sheetClose').focus();
}

async function openTimeline(id, title) {
  const revision = ++sheetRevision;
  const body = $('#sheetBody');
  body.onclick = null;
  body.innerHTML = `<div class="claim">${esc(title || '')}</div>${loadingList('正在读取时间线…')}`;
  showSheet('承诺时间线');
  try {
    const timeline = await bridge.call('commitment-timeline', { id });
    if (revision !== sheetRevision) return;
    if (!timeline) { body.innerHTML = '<p class="empty">承诺资料暂不可用</p>'; return; }
    const steps = timeline.events.map((step, index) => {
      const source = step.evidence;
      const context = [step.at, step.actor].filter(Boolean).map(esc).join(' · ');
      const change = step.kind === 'Rescheduled' ? (step.due ? '新期限 ' + esc(step.due) : '已清除期限')
        : step.kind === 'Reminded' && step.due ? '计划提醒 ' + esc(step.due) : '';
      const text = source?.text && (step.kind === 'Origin' || step.kind === 'Mentioned')
        ? `<blockquote class="timeline-quote"><p>${esc(source.text)}</p></blockquote>` : '';
      const link = source && !source.meetingDeleted
        ? `<button type="button" class="btn text sm" data-timeline-source="${index}">${esc(source.meetingTitle || '打开原会议')}${source.time ? ' · ' + esc(source.time) : ''}</button>` : '';
      const [label, glyph] = timelineEvents[step.kind] || [step.kind, 'clock'];
      return `<li class="timeline-step" data-timeline-kind="${esc(step.kind)}"><span class="timeline-icon">${icon(glyph)}</span><strong>${esc(label)}</strong><small>${context}</small>${change ? `<p>${change}</p>` : ''}${text}${link}</li>`;
    }).join('');
    body.innerHTML = `<div class="claim">${esc(timeline.title || title || '')}</div>`
      + (timeline.secondMention ? `<p class="timeline-mention">${esc(timeline.secondMention)}</p>` : '')
      + (steps ? `<ol class="commitment-timeline">${steps}</ol>` : '<p class="empty">暂无承诺记录</p>');
    body.onclick = event => {
      const button = event.target.closest('[data-timeline-source]');
      if (!button) return;
      const source = timeline.events[Number(button.dataset.timelineSource)].evidence;
      closeSheet();
      void call(source.available ? 'open-evidence' : 'open-meeting',
        { meetingId: source.meetingId, lineId: source.lineId, play: source.canPlay });
    };
  } catch (error) {
    if (revision === sheetRevision) body.innerHTML = `<p class="empty">${esc(error.message)}</p>`;
  }
}

function openSheet(item) {
  if (!item) return;
  ++sheetRevision;
  const quotes = item.evidence || [];
  $('#sheetBody').innerHTML = `<div class="claim"><small>${esc(item.kind === 'habit' ? '改期依据' : item.kind === 'complete' ? '可能已经完成' : item.kind === 'reschedule' ? '可能需要改期' : item.direction === 'waiting' ? '在等别人' : item.state === 'suggested' ? '会议中提到' : '我答应的')}</small>${esc(item.title)}</div>`
    + (item.state ? '<button type="button" class="btn plain sm" data-current-timeline>查看承诺时间线</button>' : '')
    + (item.samples?.length ? `<ul class="habit-samples">${item.samples.map(sample => `<li>${esc(sample.label)}${sample.time ? `<div class="note">${esc(sample.time)}</div>` : ''}</li>`).join('')}</ul>` : '')
    + (quotes.length ? quotes.map((q, i) => `<div class="quote">
        <div class="who">${esc(q.speaker)}<span class="ts">${esc(q.meetingTitle)}${q.time ? ' · ' + esc(q.time) : ''}</span></div>
        ${q.before ? `<div class="ctx">${esc(q.before)}</div>` : ''}
        <div class="txt"><mark>${esc(q.text)}</mark></div>
        ${q.after ? `<div class="ctx">${esc(q.after)}</div>` : ''}
        ${q.available ? `<div class="acts"><button class="btn tint sm" data-q="${i}" data-play="1">${icon('play')}播放这一句</button><button class="btn plain sm" data-q="${i}">${icon('open')}在原始转写中查看</button></div>` : `<div class="ctx">原转写已变更，无法定位到这句</div>`}
      </div>`).join('') : `<div class="empty">没有可显示的原话</div>`);
  $('#sheetBody').onclick = e => {
    if (e.target.closest('[data-current-timeline]')) { void openTimeline(item.id, item.title); return; }
    const b = e.target.closest('[data-q]'); if (!b) return;
    const q = quotes[+b.dataset.q]; closeSheet();
    call('open-evidence', { meetingId: q.meetingId, lineId: q.lineId, play: !!b.dataset.play });
  };
  showSheet('原话依据');
}
function closeSheet() {
  if ($('#sheet').inert) return;
  ++sheetRevision;
  $('#page').inert = false;
  $('#sheet').inert = true;
  $('#sheet').classList.remove('on');
  $('#scrim').classList.remove('on');
  (sheetAnchor?.isConnected && $('#page').contains(sheetAnchor) ? sheetAnchor : $('#filter .on')).focus({ preventScroll: true });
}
$('#sheetClose').onclick = closeSheet; $('#scrim').onclick = closeSheet;

/* ---------- filter and keyboard ---------- */
function chooseFilter(key) {
  filter = key;
  for (const button of $$('#filter button')) {
    const selected = button.dataset.filter === filter;
    button.classList.toggle('on', selected);
    button.setAttribute('aria-pressed', selected);
  }
}
$$('#filter button').forEach(b => b.onclick = () => { chooseFilter(b.dataset.filter); if (state) renderLists(state); });
document.addEventListener('keydown', e => {
  if (e.key === 'Escape') { closeMenus(true); closeSheet(); }
  if (e.key === 'Tab' && !$('#sheet').inert) {
    const buttons = $$('#sheet button');
    const index = buttons.indexOf(document.activeElement);
    if (e.shiftKey ? index <= 0 : index >= buttons.length - 1) {
      (e.shiftKey ? buttons.at(-1) : buttons[0]).focus();
      e.preventDefault();
    }
  }
  const menu = $('.menu.on');
  if (menu && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) {
    const items = $$('button', menu).filter(button => button.getClientRects().length), i = items.indexOf(document.activeElement);
    items[(i + (e.key === 'ArrowDown' ? 1 : items.length - 1)) % items.length]?.focus(); e.preventDefault();
  }
});

bridge.on('followups', render);
bridge.on('companion-tasks', ids => {
  clearTimeout(companionTimer);
  companionIds = new Set(ids);
  companionScroll = true;
  if (state) renderLists(state);
});
bridge.on('commitment-timeline', id => void openTimeline(id));
bridge.ready();

// Plain text a person can paste into any chat; nothing is sent from here.
async function copyReminder(task) {
  if (!task) return;
  const lines = [`【跟进提醒】${task.title}`];
  if (task.owner) lines.push(`负责人：${task.owner}`);
  if (task.recipient) lines.push(`交给：${task.recipient}`);
  if (task.due?.label) lines.push(`期限：${task.due.label}`);
  if (task.meetingTitle && !task.meetingDeleted) lines.push(`来源：${task.meetingTitle}`);
  try { await navigator.clipboard.writeText(lines.join('\n')); toast('已复制，可直接粘贴发送'); }
  catch { toast('复制失败，请重试'); }
}

// Group open items by project, with the busiest projects first.
let groupMode = 'deadline';
function projectSections(open, section) {
  const byProject = new Map();
  for (const t of open) { const key = t.project || '未归类'; if (!byProject.has(key)) byProject.set(key, []); byProject.get(key).push(t); }
  return [...byProject.entries()]
    .sort((a, b) => (a[0] === '未归类') - (b[0] === '未归类') || b[1].length - a[1].length)
    .map(([name, items]) => section(esc(name),
      items.sort((a, b) => deadlineGroups.findIndex(g => g[0] === a.deadlineGroup) - deadlineGroups.findIndex(g => g[0] === b.deadlineGroup)),
      row, 'project')).join('');
}
document.getElementById('groupMode')?.addEventListener('click', e => {
  const b = e.target.closest('[data-mode]'); if (!b) return;
  groupMode = b.dataset.mode;
  for (const x of document.querySelectorAll('#groupMode button')) { x.classList.toggle('on', x === b); x.setAttribute('aria-pressed', x === b); }
  if (state) renderLists(state);
});
