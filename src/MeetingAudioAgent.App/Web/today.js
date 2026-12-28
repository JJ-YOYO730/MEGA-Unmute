let lastDay = null;
// 今日概览：渲染由桌面端推送的状态，并把操作发回桌面端。
let state = null, clock = null, popTask = null;
let dayRetry = null;
const pendingRecordingRetries = new Set();
let dayFeedbackTimer = null, liveExpiryTimer = null;

const call = (method, args) => bridge.call(method, args).catch(e => { toast(e.message, null, 'error'); throw e; });

function render(s) {
  state = s;
  renderDay(s.day);
  renderTimeline(s.meetings, s.day, s.recording);
  renderWeather(s.meetings, s.recording);
  renderLive(s.live);
  renderPipActivity(s.personal);
  renderFollow(s.follow, s.readOnly);
  renderHighlights(s.highlights, s.day);
  renderAgenda(s.agenda, s.day);
  renderIssues(s.issues);
  if (s.dates) { $('#dTomorrow').textContent = s.dates.tomorrow; $('#dFriday').textContent = s.dates.friday; $('#dMonday').textContent = s.dates.monday; }
}

function renderPipActivity(p) {
  const panel = $('#pipActivity');
  const weekly = p?.total > 0, value = weekly ? Math.round(100 * p.completed / p.total) : p?.share;
  panel.hidden = value == null;
  if (panel.hidden) return;
  $('#pipActivityFacts').innerHTML = weekly ? `这周答应的 ${p.total} 件做完了 ${p.completed} 件`
    : `上一场「<button data-meeting="${esc(p.meetingId)}">${esc(p.meetingTitle)}</button>」你约说了 ${value}%`;
  const label = $('#metricLabel');
  label.textContent = weekly ? `已完成 ${p.completed} / ${p.total} 件` : '估算发言占比';
  label.title = weekly ? '' : `人工确认 ${new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 1 }).format(p.confirmedSpeechMs / 1000)} 秒，估算包含自动归属的发言`;
  const digits = $('#digits');
  $('.meter i').style.width = value + '%';
  if (!digits.childElementCount && !matchMedia('(prefers-reduced-motion: reduce)').matches) {
    digits.innerHTML = `<i>0</i><i>${Math.round(value / 2)}</i><i>${value}</i>`;
    panel.classList.add('roll');
    const final = digits.lastElementChild;
    Promise.allSettled(final.getAnimations().map(a => a.finished)).then(() => {
      if (digits.lastElementChild !== final) return;
      panel.classList.remove('roll');
      digits.replaceChildren(final);
    });
  } else if (digits.childElementCount !== 1 || digits.dataset.value !== String(value)) {
    panel.classList.remove('roll');
    const final = document.createElement('i');
    final.textContent = value;
    digits.replaceChildren(final);
  }
  digits.dataset.value = value;
}

function renderDay(d) {
  if (lastDay && lastDay.key !== d.key) $('#page').scrollTop = 0;
  lastDay = d;
  $('#dayTitle').textContent = d.isToday ? '今日概览' : '当日概览';
  $('#page').setAttribute('aria-label', $('#dayTitle').textContent);
  $('#dayDate').textContent = d.date;
  $('#dayYear').textContent = d.weekday;
  $('#todayBtn').classList.toggle('on', d.isToday);
  $('#legacyCount').textContent = `${d.legacy.length} 场会议可用新版流程重新整理`;
  $('#reorganizeAll').disabled = !d.canReorganize;
  // Only the most important notice is shown at the top; the rest stay one click away.
  const notices = [['#serviceNotice', d.missingService], ['#legacyNotice', d.legacy.length > 0]]
    .filter(([, on]) => on).map(([id]) => id);
  const expanded = $('#moreNotices').dataset.open === '1';
  for (const id of ['#serviceNotice', '#legacyNotice'])
    $(id).hidden = !notices.includes(id) || (!expanded && id !== notices[0]);
  $('#moreNotices').hidden = notices.length < 2;
  $('#moreNotices').textContent = expanded ? '收起其他提示' : `另有 ${notices.length - 1} 条提示`;
  renderDayFeedback(d);
  $('#pipWear').dataset.holiday = d.holiday || '';
}

function renderDayFeedback(day) {
  clearTimeout(dayFeedbackTimer);
  const action = dayRetry?.key === day.key ? dayRetry : null;
  const feedback = $('#dayFeedback');
  const retry = $('#retryDay');
  retry.hidden = !day.canRetry;
  retry.textContent = day.requiresReview ? '核对后重新整理' : '重试当日重点';
  retry.disabled = !!action?.submitting;
  feedback.textContent = action?.submitting ? '正在提交当日重点整理…'
    : action?.error || day.notice || (day.successMs > 0 ? '当日重点已更新。' : '');
  retry.title = retry.hidden ? '' : feedback.textContent;
  if (!action?.submitting && !action?.error && !day.notice && day.successMs > 0)
    dayFeedbackTimer = setTimeout(() => feedback.textContent = '', day.successMs);
}

function renderLive(l) {
  clearTimeout(liveExpiryTimer);
  const card = $('#live');
  card.className = 'live ' + l.mode;
  card.hidden = !l.visible || ['idle','monitoring'].includes(l.mode);
  if (l.mode === 'ready') liveExpiryTimer = setTimeout(() => card.hidden = true, l.expiresInMs);
  $('#liveWhat').textContent = l.what;
  const detail = $('#liveSub');
  detail.textContent = l.sub || '';
  detail.hidden = !l.sub;
  $('#liveActs').innerHTML = (l.actions || []).map((a, i) =>
    `<button class="${l.mode === 'ready' ? 'live-link' : 'btn ' + (a.tone || 'plain')}" data-live="${i}">${esc(a.label)}${l.mode === 'ready' ? icon('chev') : ''}</button>`).join('');
  const pipe = $('#pipeline'); pipe.hidden = l.stage < 0 || !['working', 'recording'].includes(l.mode);
  $$('.st', pipe).forEach((st, i) => {
    st.className = 'st' + (i < l.stage ? ' done' : i === l.stage ? (l.failed ? ' fail' : ' now') : '');
    $('span', st).style.width = Math.round((l.progress?.[i] ?? (i < l.stage ? 1 : 0)) * 100) + '%';
  });
  clearInterval(clock);
  $('#liveTimer').textContent = l.counter || '';
  const timer = $('#recElapsed');
  if (timer && state.recording?.startedAt) {
    const start = Date.parse(state.recording.startedAt);
    const tick = () => { const s = Math.max(0, Math.floor((Date.now() - start) / 1000)); timer.textContent = [Math.floor(s / 3600), Math.floor(s / 60) % 60, s % 60].map(v => String(v).padStart(2, '0')).join(':'); };
    tick(); clock = setInterval(tick, 1000);
  }
}

function renderFollow(f, readOnly) {
  const card = $('#followCard');
  const list = $('#followList');
  if (state.day.isToday && $('.completing', list)) return;
  card.hidden = !state.day.isToday || !f.items.length;
  if (card.hidden) {
    list.replaceChildren();
    list.rendered = null;
    return;
  }
  const key = JSON.stringify([f, readOnly]);
  if (list.rendered === key) return;
  list.rendered = key;
  list.innerHTML = f.items.map(t => `
    <div class="task" data-id="${esc(t.id)}">
      <button class="check" data-op="${t.kind === 'suggested' ? 'accept' : 'complete'}" aria-label="${t.kind === 'suggested' ? '确认' : '完成'}：${esc(t.title)}" ${readOnly ? 'disabled' : ''}>${t.kind === 'suggested' ? '?' : icon('check')}</button>
      <div><div class="t selectable">${esc(t.title)}</div>
        ${t.meetingId ? `<div class="from"><button data-meeting="${t.meetingId}">${esc(t.meetingTitle || '原会议')}</button></div>` : ''}</div>
      <div class="acts">${readOnly ? '' : t.kind === 'suggested'
        ? `<button class="btn tint sm" data-op="accept">确认</button><button class="btn plain sm" data-op="dismiss">忽略</button>`
        : `<button class="btn plain sm" data-op="postpone" aria-haspopup="menu">推迟</button>`}</div>
      <span class="pill ${t.kind === 'suggested' || (t.due && !t.waiting) ? 'warn' : ''}" title="${esc(t.when)}">${esc(t.waiting && t.kind === 'open' ? '等对方' : t.when)}</span>
    </div>`).join('');
  enterList(list, '.task');
}

function renderTimeline(meetings, day, recording) {
  const tl = $('#timeline');
  if (recording) meetings = [{ ...recording, tone: 'recording', state: '录音中' }, ...meetings];
  const sameDay = tl.dataset.day === day.key;
  const expanded = new Set(sameDay ? $$('details[open][data-segments]', tl).map(d => d.dataset.segments) : []);
  const active = sameDay && tl.contains(document.activeElement) ? document.activeElement : null;
  const activeGroup = active?.closest('details')?.dataset.segments;
  tl.dataset.day = day.key;
  const recent = meetings.find(m => m.tone === 'ok');
  if (!meetings.length) {
    tl.innerHTML = `<div class="empty"><img class="empty-pip" src="AppIconSmall.png" alt="" width="40" height="40"><b>${day.isToday ? '今天还没有会议' : '这一天没有会议'}</b></div>`;
    return;
  }
  tl.innerHTML = meetings.map(m => `
    <button class="tl-item ${m.tone}" ${m.tone === 'recording' ? 'data-call="capture-open"' : `data-meeting="${m.id}"`} aria-label="${esc([m.start,m.title,m.sourceLabel,m.state].filter(Boolean).join('，'))}">
      <div><div class="t1">${esc(m.start)}</div>${m.end && m.end !== m.start ? `<div class="t2">${esc(m.end)}</div>` : ''}</div>
      <span class="route-node ${m === recent ? 'recent' : ''}" aria-hidden="true"></span>
      <div title="${esc(m.summary)}"><div class="tl-title"><h3>${esc(m.title)}</h3>${m.sourceLabel ? `<span class="meeting-source-label">${esc(m.sourceLabel)}</span>` : ''}${m.segments?.length ? `<span class="tl-merge-badge">合并 ${m.segmentCount} 段</span>` : ''}</div>
        ${m.tone === 'recording' ? '<div class="m">录制时长 <span id="recElapsed"></span></div>' : ''}</div>
      <span class="pill ${m.tone}">${esc(m.tone === 'ok' ? '纪要已就绪' : m.state)}${m.tone === 'recording' ? '<span class="wave" aria-hidden="true"><i></i><i></i><i></i><i></i><i></i></span>' : ''}</span>
    </button>
    ${m.transcriptionProblem ? `<div class="problem">${icon('warn')}<span class="grow">${esc(m.transcriptionProblem.text)}</span>
      ${m.transcriptionProblem.canRetry && !state.readOnly ? `<button type="button" class="btn tint sm" data-callname="retry-failed" data-callid="${esc(m.id)}" ${pendingRecordingRetries.has(m.id) ? 'disabled' : ''}>重试失败片段</button>` : ''}
      <button type="button" class="btn plain sm" data-callname="open-transcript" data-callid="${esc(m.id)}">打开原始转写</button></div>` : ''}
    ${m.problem ? `<div class="problem">${icon('warn')}<span class="grow">${esc(m.problem.text)}</span>${m.problem.action ? `<button class="btn tint sm" data-callname="${esc(m.problem.action.call)}" data-callid="${m.id}">${esc(m.problem.action.label)}</button>` : ''}</div>` : ''}
    ${m.segments?.length ? `<details class="tl-segments" data-segments="${esc(m.id)}" ${expanded.has(m.id) ? 'open' : ''}>
      <summary>查看 ${m.segments.length} 段原始分段录音</summary>
      ${m.segments.map(child => `<button type="button" data-meeting="${esc(child.id)}"><span class="num">${esc(child.start)}</span>${esc(child.title)}</button>`).join('')}
    </details>` : ''}`).join('');
  if (active) {
    const group = activeGroup && $(`[data-segments="${CSS.escape(activeGroup)}"]`, tl);
    const focus = active.dataset.meeting ? $(`[data-meeting="${CSS.escape(active.dataset.meeting)}"]`, group || tl)
      : active.dataset.callname ? $(`[data-callname="${CSS.escape(active.dataset.callname)}"][data-callid="${CSS.escape(active.dataset.callid)}"]`, tl)
      : active.tagName === 'SUMMARY' && group ? $('summary', group) : null;
    focus?.focus({ preventScroll: true });
  }
  enterList(tl, '.tl-item');
}

function renderHighlights(items, day) {
  const ul = $('#highlights');
  ul.hidden = day.missingService || !items.length;
  // Group consecutive points from the same meeting so the meeting title shows once.
  const groups = [];
  for (const h of items) {
    const last = groups[groups.length - 1];
    if (last && last.source === h.source && last.meetingId === h.meetingId) last.texts.push(h.text);
    else groups.push({ source: h.source, meetingId: h.meetingId, texts: [h.text] });
  }
  ul.innerHTML = groups.map(g => `<li>${g.meetingId ? `<button class="src" data-meeting="${g.meetingId}">${esc(g.source)}${icon('chev')}</button>` : g.source ? `<span class="src">${esc(g.source)}</span>` : ''}
    <ul class="hl-points">${g.texts.map(text => `<li class="selectable">${esc(text)}</li>`).join('')}</ul></li>`).join('');
}

function renderAgenda(agenda, day) {
  let section = $('#agendaCard');
  if (!agenda) { section?.remove(); return; }
  if (!section) {
    const template = $('#agendaTemplate');
    template.before(template.content.cloneNode(true));
    section = $('#agendaCard');
  }
  const rows = agenda.rows;
  const list = $('#agendaList', section);
  const key = JSON.stringify([day.key, agenda]);
  if (list.rendered === key) return;
  list.rendered = key;
  const expanded = new Set(list.dataset.day === day.key ? $$('details[open]', list).map(row => row.dataset.event) : []);
  list.dataset.day = day.key;
  list.innerHTML = rows.length ? rows.map(row => {
    const line = `<span class="agenda-time"><strong>${esc(row.start)}</strong>${row.end ? `<span>${esc(row.end)}</span>` : ''}</span>
      <span class="agenda-node" aria-hidden="true"></span><span class="agenda-title">${esc(row.title)}</span>
      <span class="agenda-source">${esc(row.provider)}</span>${row.targets.length ? icon('chev') : ''}`;
    if (!row.targets.length) return `<div class="agenda-row"><div class="agenda-line">${line}</div></div>`;
    const targets = row.targets.map(target => `<span>${esc(target.provider)} · ${esc(target.status)}</span>`).join('');
    return `<details class="agenda-row" data-event="${esc(row.key)}"${expanded.has(row.key) ? ' open' : ''}>
      <summary class="agenda-line">${line}</summary><div class="agenda-copies"><span>同步占位</span>${targets}</div></details>`;
  }).join('') : `<p class="hint agenda-empty">${agenda.notice ? '暂无可显示的日程。' : day.isToday ? '今天没有日程。' : '这一天没有日程。'}</p>`;
}

function renderIssues(items) {
  $('#issuesCard').hidden = !items.length;
  $('#issues').innerHTML = items.map(x => `<div class="issue"><span class="st-dot warn"></span><div>${esc(x.text)}<br>
    ${x.action ? `<button class="btn text sm" data-callname="${esc(x.action.call)}" data-callid="${x.meetingId || ''}">${esc(x.action.label)}</button>` : ''}</div></div>`).join('');
}

/* ---------- actions ---------- */
function removeRow(row) { row.classList.add('leaving'); }
async function followUp(id, op, extra) { return call('followup', { id, op, ...extra }); }

document.addEventListener('click', async e => {
  const companion = e.target.closest('[data-card]');
  if (companion) {
    if ($('#nowDialog').open) $('#nowDialog').close();
    try { await call('open-companion', { id: companion.dataset.card }); } catch { }
    return;
  }
  const meeting = e.target.closest('[data-meeting]');
  if (meeting) { call('open-meeting', { id: meeting.dataset.meeting }); return; }
  const named = e.target.closest('[data-callname]');
  if (named?.dataset.callname === 'retry-failed') {
    const id = named.dataset.callid;
    if (state.readOnly || pendingRecordingRetries.has(id)) return;
    pendingRecordingRetries.add(id);
    named.disabled = true;
    try { await call('retry-failed', { id }); }
    catch { /* call already displayed the failure. */ }
    finally {
      pendingRecordingRetries.delete(id);
      const current = $(`#timeline [data-callname="retry-failed"][data-callid="${CSS.escape(id)}"]`);
      if (current) current.disabled = false;
    }
    return;
  }
  if (named) { call(named.dataset.callname, { id: named.dataset.callid || null }); return; }
  const generic = e.target.closest('[data-call]');
  if (generic) { call(generic.dataset.call); return; }
  const live = e.target.closest('[data-live]');
  if (live) {
    const a = state.live.actions[+live.dataset.live];
    if (a.call === 'open-ready-minutes') $('#live').hidden = true;
    live.disabled = true;
    call(a.call, a.args).finally(() => live.disabled = false);
    return;
  }

  const op = e.target.closest('[data-op]');
  if (op) {
    const row = op.closest('[data-id]'), id = row.dataset.id, kind = op.dataset.op;
    if (kind === 'postpone') { e.stopPropagation(); openPop(op, id); return; }
    row.inert = true;
    row.classList.add(kind === 'complete' ? 'completing' : 'leaving');
    try {
      if (kind === 'complete') {
        await Promise.all([followUp(id, kind), ...row.getAnimations({subtree:true}).map(a => a.finished.catch(() => {}))]);
        row.remove();
        if (!state.follow.items.some(t => t.id === id)) renderFollow(state.follow, state.readOnly);
        toast('已完成', () => followUp(id, 'reopen'));
      }
      if (kind === 'dismiss') { await followUp(id, 'dismiss'); toast('已忽略这条建议', () => followUp(id, 'restore')); }
      if (kind === 'accept') { await followUp(id, 'accept'); toast('已加入我的跟进'); }
    } catch { row.inert = false; row.classList.remove('completing', 'leaving'); }
    return;
  }
  if (!e.target.closest('.pop')) closePop();
});

$('#prevDay').onclick = () => call('day', { offset: -1 });
$('#nextDay').onclick = () => call('day', { offset: 1 });
$('#todayBtn').onclick = () => call('day', { offset: 0 });
$('#retryDay').onclick = async () => {
  if (!lastDay?.canRetry || dayRetry?.submitting) return;
  const action = dayRetry = { key: lastDay.key, submitting: true };
  renderDayFeedback(lastDay);
  try {
    const result = await bridge.call('retry-day', { date: action.key });
    action.submitting = false;
    if (lastDay.key === action.key) renderDayFeedback({ ...lastDay, ...result });
  } catch (error) {
    action.submitting = false;
    action.error = error.message;
    if (lastDay.key === action.key) renderDayFeedback(lastDay);
  }
};
const legacyDialog = $('#legacyDialog');
let legacyIds = [];
$('#reorganizeAll').onclick = () => {
  legacyIds = [...state.day.legacy];
  legacyDialog.returnValue = '';
  const per = lastDay && lastDay.meetingTokens;
  const wan = n => (n / 10000).toFixed(n >= 100000 ? 0 : 1);
  const estimate = per ? `按以往用量，预计约 ${wan(per * legacyIds.length * 0.8)}–${wan(per * legacyIds.length * 1.25)} 万 token。` : '暂无以往用量，无法预估。';
  $('#legacyConfirmText').textContent = `将重新整理 ${legacyIds.length} 场会议，会调用文字服务。${estimate}用量计入 token 明细。`;
  legacyDialog.showModal();
};
legacyDialog.onclose = () => {
  if (legacyDialog.returnValue === 'confirm') void call('reorganize-legacy', { ids: legacyIds }).catch(() => {});
};

function openPop(anchor, id) {
  popTask = id;
  const r = anchor.getBoundingClientRect(), pop = $('#datePop');
  pop.style.top = Math.min(innerHeight - 160, r.bottom + 6) + 'px';
  pop.style.left = Math.max(12, r.right - 236) + 'px';
  pop.classList.add('on');
  $('button', pop).focus();
}
function closePop() { $('#datePop').classList.remove('on'); popTask = null; }
$$('#datePop button').forEach(b => b.onclick = async e => {
  e.stopPropagation();
  const id = popTask; closePop(); if (!id) return;
  const row = $(`.task[data-id="${CSS.escape(id)}"]`);
  try {
    const result = await followUp(id, 'postpone', { when: b.dataset.when });
    if (row && b.dataset.when !== 'eod') removeRow(row);
    toast('已推迟到 ' + (result?.label || b.firstChild.textContent), () => followUp(id, 'due', { dueUtc: result?.previousDueUtc ?? null }));
  } catch { }
});

document.addEventListener('keydown', e => {
  if (e.key === 'Escape') closePop();
  const pop = $('#datePop');
  if (pop.classList.contains('on') && (e.key === 'ArrowDown' || e.key === 'ArrowUp')) {
    const items = $$('button', pop), i = items.indexOf(document.activeElement);
    items[(i + (e.key === 'ArrowDown' ? 1 : items.length - 1)) % items.length].focus(); e.preventDefault();
  }
});

bridge.on('today', render);
const nowDialog = $('#nowDialog');
function nowRows(cards) {
  return cards.map(card => `
    <button type="button" class="now-row" data-card="${esc(card.id)}"
      aria-label="${esc((card.isUnread ? '未读，' : '') + card.title + '。' + card.pipTime + '。' + card.summary)}"${card.isUnread ? ' title="蓝点表示未读"' : ''}>
      <span class="now-dot${card.isUnread ? ' unread' : ''}" aria-hidden="true"></span>
      <img src="${esc(card.avatar)}" alt="" width="28" height="28">
      <span class="now-text"><strong>${esc(card.title)}</strong><span>${esc(card.pipTime)}</span><span>${esc(card.summary)}</span></span>
      ${icon('chev')}
    </button>`).join('');
}
let nowCards = [];
$('#nowAll').onclick = () => {
  $('#nowDialogList').innerHTML = nowRows(nowCards);
  if (!nowDialog.open) nowDialog.showModal();
};
$('#nowClose').onclick = () => nowDialog.close();
bridge.on('companion-now', cards => {
  nowCards = cards;
  $('#nowCard').hidden = !cards.length;
  $('#nowList').innerHTML = nowRows(cards.slice(0, 3));
  $('#nowAll').textContent = `全部 ${cards.length} 条 ›`;
  if (nowDialog.open) {
    if (cards.length) $('#nowDialogList').innerHTML = nowRows(cards);
    else nowDialog.close();
  }
});
bridge.on('daily-open', () => {
  if (legacyDialog.open) legacyDialog.close('cancel');
  if (nowDialog.open) nowDialog.close();
  closePop();
});
// Wait for weekly.js to attach its handlers before accepting a pending Pip navigation.
document.addEventListener('DOMContentLoaded', () => bridge.ready(), { once: true });

document.addEventListener('click', e => {
  const more = e.target.closest('#moreNotices');
  if (!more || !lastDay) return;
  more.dataset.open = more.dataset.open === '1' ? '0' : '1';
  renderDay(lastDay);
});

// "Meeting weather": a light read of how packed the day is, from start/end times only.
function renderWeather(meetings, recording) {
  const el = $('#weather');
  const minutes = t => { const m = /^(\d{1,2}):(\d{2})$/.exec(t || ''); return m ? +m[1] * 60 + +m[2] : null; };
  const all = recording ? [recording, ...meetings] : meetings;
  const total = all.reduce((sum, m) => { const a = minutes(m.start), b = minutes(m.end); return sum + (a != null && b != null && b > a ? b - a : 30); }, 0);
  const n = all.length;
  const [kind, text] = n === 0 ? ['sun', '今天很清静'] : n <= 2 && total < 90 ? ['sun', '会不多'] : n <= 4 && total < 200 ? ['cloud', `${n} 场会，节奏适中`] : ['storm', `${n} 场会，记得喝水`];
  const icons = {
    sun: '<svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="4.2" fill="#FFB020"/><g stroke="#FFB020" stroke-width="1.8" stroke-linecap="round"><path d="M12 2.8v2.4M12 18.8v2.4M2.8 12h2.4M18.8 12h2.4M5.5 5.5l1.7 1.7M16.8 16.8l1.7 1.7M5.5 18.5l1.7-1.7M16.8 7.2l1.7-1.7"/></g></svg>',
    cloud: '<svg viewBox="0 0 24 24"><circle cx="9" cy="9" r="3.2" fill="#FFB020"/><path d="M7.5 18.5h9a3.6 3.6 0 0 0 .4-7.2 5 5 0 0 0-9.5 1.4A2.9 2.9 0 0 0 7.5 18.5z" fill="#AFC6E6"/></svg>',
    storm: '<svg viewBox="0 0 24 24"><path d="M7 15h10a3.8 3.8 0 0 0 .4-7.6 5.3 5.3 0 0 0-10.1 1.5A3.1 3.1 0 0 0 7 15z" fill="#8FA6C8"/><path d="M12.5 13.5l-2.5 4h2.6l-1.6 4 4.5-5.6h-2.6l1.6-2.4z" fill="#FFB020"/></svg>'
  };
  el.innerHTML = `${icons[kind]}<span>${esc(text)}</span>`;
  el.hidden = !state?.day?.isToday;
}
