// 全部录音：按周分组的录音库，多选操作、筛选与试听。
let state = null, chip = 0, flat = false, filterText = '', anchorId = null, player = { active: false };
let menuAnchor = null;
let scanActive = false;
let merging = false;
let retrying = false;
let previousOnly = false;
const selected = new Set(), collapsed = new Set();
const call = (method, args) => bridge.call(method, args).catch(e => { toast(e.message, null, 'error'); throw e; });
const collectionFor = v => v === 5 ? 'filtered' : v === 6 ? 'deleted' : 'library';
let rosters = new Map();
const rosterObserver = new IntersectionObserver(entries => {
  for (const { target, isIntersecting } of entries) {
    if (!isIntersecting) continue;
    rosterObserver.unobserve(target);
    void fillRoster(target);
  }
}, { root: $('#page') });

async function fillRoster(target) {
  const rec = target.closest('.rec'), id = rec.dataset.id, cache = rosters;
  if (!cache.has(id)) cache.set(id, bridge.call('participants', { id }));
  try {
    const roster = await cache.get(id);
    if (!target.isConnected || !roster) return;
    const { names, unknownCount, hasPending } = roster;
    if (!names.length && !unknownCount && !hasPending) return;
    const unknown = unknownCount ? `另有 ${unknownCount} 个匿名发言分组` : '';
    target.title = [...names, unknown, hasPending ? '有待归属发言' : ''].filter(Boolean).join('、');
    rec.setAttribute('aria-label', rec.getAttribute('aria-label') + '，参会人：' + target.title);
    if (!names.length) {
      const meta = target.closest('.rec-meta');
      meta.title = [meta.title, target.title].filter(Boolean).join(' · ');
    }
    target.replaceChildren(...names.slice(0, 3).map(personAvatar));
    if (names.length > 3) target.append('+' + (names.length - 3));
  } catch (error) { cache.delete(id); bridgeLog(error.message); }
}

/* ---------- render ---------- */
function render(s) {
  if (state?.rosterRevision !== s.rosterRevision) rosters = new Map();
  state = s;
  if (!s.previousMinutes && previousOnly) {
    previousOnly = false;
    setChip(0, false);
    selected.clear(); anchorId = null;
  }
  window.__renders = (window.__renders || 0) + 1;
  if (s.collection === collectionFor(chip)) {
    const ids = new Set(s.rows.map(r => r.id));
    for (const id of selected) if (!ids.has(id)) selected.delete(id);
  }
  $('#captureBtn').hidden = !s.hasCapture;
  $('#scanBtn').disabled = s.readOnly || scanActive;
  const sw = $('#autoSwitch');
  sw.disabled = s.readOnly;
  sw.setAttribute('role', s.autoRun === null ? 'checkbox' : 'switch');
  sw.setAttribute('aria-checked', s.autoRun === null ? 'mixed' : String(s.autoRun === true));
  sw.classList.toggle('on', s.autoRun === true); sw.classList.toggle('mixed', s.autoRun === null); sw.classList.toggle('disabled', s.readOnly);
  sw.title = s.autoHint || '会议自动录音在设置中单独控制';
  $('#autoLabel').textContent = s.autoLabel || '自动运行';
  sw.setAttribute('aria-label', '自动运行，' + $('#autoLabel').textContent + '。' + sw.title);
  sw.classList.toggle('waiting', !!s.needsSetup);
  renderNotes(s);
  renderList();
}

function renderNotes(s) {
  const notes = [];
  if (s.needsSetup && !s.readOnly) {
    const hint = (s.autoHint || '').split('。')[0];
    notes.push('<div class="note-bar info"><span class="grow">' + esc(hint) +
      '。会议自动录音单独控制。</span><button class="btn plain sm" data-call="processing-settings">检查设置</button></div>');
  }
  if (s.failedMinutes) {
    const failed = s.failedMinutes;
    const quota = failed.quota ? '，其中 ' + failed.quota + ' 场额度不足' : '';
    const reset = failed.reset ? '<small>' + esc(failed.reset) + '</small>' : '';
    const quotaAction = failed.retryableQuota ? '<button class="btn plain sm" data-call="retry-quota-minutes">仅重试额度不足（' + failed.retryableQuota + '）</button>' : '';
    const allAction = failed.retryable > failed.retryableQuota ? '<button class="btn plain sm" data-call="retry-minutes">重试全部失败纪要（' + failed.retryable + '）</button>' : '';
    const retry = quotaAction || allAction ? '<div class="minutes-retry">' + quotaAction + allAction + '</div>' : '';
    notes.push('<div class="note-bar warn minutes-failures"><span class="grow">共有 ' + failed.count + ' 场纪要整理失败' +
      quota + (retry ? '。确认后只重试纪要。' : '。请在会议详情中核对。') + reset + '</span>' + retry + '</div>');
  }
  if (s.previousMinutes && !s.readOnly) {
    const prior = s.previousMinutes;
    const reason = [prior.quota ? prior.quota + ' 场额度不足' : '', prior.uncertain ? prior.uncertain + ' 场结果不确定' : ''].filter(Boolean).join('，');
    notes.push('<div class="note-bar warn minutes-failures"><span class="grow">原配置有 ' + prior.count + ' 场纪要待核对' +
      (reason ? '，其中 ' + reason : '') + '。文字服务配置已变更，批量重试会跳过这些会议。' +
      (prior.reset ? '<small>' + esc(prior.reset) + '</small>' : '') +
      '</span><button class="btn plain sm" id="previousMinutes" aria-pressed="' + previousOnly + '">' +
      (previousOnly ? '返回全部录音' : '查看这些会议') + '</button></div>');
  }
  if (s.queue) {
    const pauseControl = s.queue.canTogglePause ? `<button class="btn ${s.queue.paused ? 'primary' : 'plain'} sm" data-call="pause-toggle">${s.queue.paused ? '恢复转写' : '暂停转写'}</button>` : '';
    notes.push(`<div class="note-bar ${s.queue.warn ? 'warn' : 'info'}"><span class="grow">${esc(s.queue.text)}</span>${pauseControl}</div>`);
  }
  const actions = [];
  if (s.continuations > 0 && !s.readOnly) actions.push(`<button class="btn plain sm" data-call="continuations">${icon('merge')}续录合并建议</button>`);
  if (s.importReport) actions.push(`<button class="btn plain sm" data-call="import-report" title="${esc(s.scanSummary)}">导入核对结果</button>`);
  if (actions.length) notes.push(`<div class="note-actions">${actions.join('')}</div>`);
  $('#notes').innerHTML = notes.join('');
}

const matches = r => (!previousOnly || r.previousService) && (!filterText || r.search.toLowerCase().includes(filterText.toLowerCase()))
  && (chip === 0 || chip > 4 || (chip === 1 && r.todo) || (chip === 2 && r.problem) || (chip === 3 && r.complete) || (chip === 4 && r.running));

function visibleRows() { return state?.collection === collectionFor(chip) ? state.rows.filter(matches) : []; }

function renderList() {
  const list = $('#list'), rows = visibleRows();
  rosterObserver.disconnect();
  closeRowMenu();
  list.classList.toggle('selecting', selected.size > 0);
  list.dataset.collection = collectionFor(chip);
  if (state.collection !== collectionFor(chip)) {
    list.innerHTML = loadingList('正在读取录音…');
    updateSelection(); return;
  }
  if (!rows.length) {
    const library = state.collection === 'library', filtered = state.rows.length > 0;
    const title = filtered ? '没有符合条件的录音' : library ? '还没有录音' : state.collection === 'filtered' ? '暂无已过滤的录音' : '暂无最近删除的录音';
    const action = filtered ? '<button class="btn plain" id="resetFilters">清除筛选</button>'
      : library && !state.readOnly ? `<button class="btn primary" data-call="import"${scanActive ? ' disabled' : ''}>${icon('plus')}导入录音文件夹</button>` : '';
    list.innerHTML = `<div class="empty-lib"><img class="empty-pip" src="AppIconSmall.png" alt="" width="40" height="40"><b>${title}</b>${action}</div>`;
    updateSelection(); return;
  }
  const groups = flat ? [''] : ['本周', '上周', '更早', '日期待核对'];
  list.innerHTML = groups.map(week => {
    const items = week ? rows.filter(r => r.week === week) : rows;
    if (!items.length) return '';
    const closed = week && collapsed.has(week);
    const heading = week ? `<button class="day-h${closed ? ' collapsed' : ''}" data-day="${week}" aria-expanded="${!closed}">${icon('chev')}<b>${week}</b></button>` : '';
    return `<section>${heading}${closed ? '' : `<div class="list" role="listbox" aria-label="${week || '全部录音'}" aria-multiselectable="true">${items.map(row).join('')}</div>`}</section>`;
  }).join('');
  $$('.rec-people', list).forEach(el => rosterObserver.observe(el));
  enterList(list, '.rec');
  updateSelection();
}

function row(r) {
  const sel = selected.has(r.id), playing = player.active && player.id === r.id;
  const selectable = state.collection !== 'deleted';
  const percent = r.percent == null ? null : Math.max(0, Math.min(100, Math.round(r.percent * 100)));
  const progress = !r.running ? '' : `<span class="mini" role="progressbar" aria-label="${esc(r.state)}"${percent == null ? '' : ` aria-valuenow="${percent}"`}>${percent == null ? '' : `<span style="transform:scaleX(${percent / 100})"></span>`}</span>`;
  const symbol = state.collection === 'deleted' ? 'trash' : state.collection === 'filtered' ? 'filter' : r.tone || 'clock';
  const status = `<span class="state ${symbol}" title="${esc([r.state, r.progressText, r.detail].filter(Boolean).join(' · '))}">${icon(symbol)}${esc(r.state)}</span>`;
  const people = state.collection === 'library' && r.hasMeeting ? '<span class="rec-people"></span>' : '';
  const date = r.time === '—' ? r.dayLabel : r.dayLabel + ' ' + r.time;
  return `<div class="rec${sel ? ' sel' : ''}${playing ? ' playing' : ''}" data-id="${r.id}" role="option" aria-selected="${sel}" tabindex="-1"
      aria-label="${esc(r.title)}，${esc(date)}，时长 ${esc(r.duration)}，${esc(r.state)}">
    <span class="${selectable ? 'check' : ''}" aria-hidden="true"></span>
    <div class="rec-heading"><div class="title-line"><div class="title" title="${esc(r.name)}">${esc(r.title)}</div>${r.sourceLabel ? `<span class="meeting-source-label rec-source-label">${esc(r.sourceLabel)}</span>` : ''}</div>
      <div class="rec-meta num" title="${esc(r.detail)}"><span>${esc(date)} · ${esc(r.duration)}</span>${people}${r.running ? status : ''}
      ${state.collection === 'library' && r.error && r.detail ? `<span class="src">${esc(r.detail)}</span>` : ''}</div></div>
    <div class="row-end">${r.running ? '' : status}<span class="acts">${rowActions(r, playing)}</span></div>${progress}</div>`;
}

function rowActions(r, playing) {
  const more = state.readOnly ? '' : `<button class="icon-btn" data-act="more" title="更多操作" aria-label="更多操作：${esc(r.title)}" aria-haspopup="menu" aria-expanded="false" aria-controls="recMenu">${icon('more')}</button>`;
  if (state.collection !== 'library') {
    if (state.readOnly) return '';
    return `<button class="btn plain sm" data-act="restore">${state.collection === 'filtered' ? '恢复到录音库' : '恢复'}</button>` +
      (state.collection === 'filtered' ? more : '<button class="btn danger sm" data-act="purge">彻底删除</button>');
  }
  return `${r.canPlay ? `<button class="icon-btn" data-act="play" title="试听" aria-label="试听：${esc(r.title)}">${icon(playing && player.playing ? 'pause' : 'play')}</button>` : ''}
      ${r.hasTranscript ? `<button class="icon-btn" data-act="transcript" title="原始转写" aria-label="原始转写：${esc(r.title)}">${icon('doc')}</button>` : ''}
      <button class="icon-btn" data-act="open" title="${r.hasMeeting ? '打开会议' : '查看录音'}" aria-label="打开：${esc(r.title)}">${icon('open')}</button>
      ${more}`;
}

function updateSelection() {
  const rows = state?.collection === collectionFor(chip) ? state.rows.filter(r => selected.has(r.id)) : [];
  $('#selCount').textContent = `已选 ${rows.length} 项`;
  const ro = state?.readOnly;
  $('#startSel').hidden = ro || !rows.some(r => r.canStart);
  $('#confirmSel').hidden = ro || !rows.some(r => r.canConfirm);
  $('#retrySel').hidden = ro || state?.collection !== 'library' || !rows.some(r => r.canRetryFailed);
  $('#retrySel').disabled = retrying;
  const merge = $('#mergeSel');
  const blockedMerge = rows.find(r => !r.canMerge);
  merge.hidden = ro || state?.collection !== 'library' || rows.length < 2;
  merge.disabled = merging || !!blockedMerge;
  merge.title = blockedMerge?.mergeBlockReason || '';
  $('#openSel').hidden = state?.collection !== 'library' || rows.length !== 1;
  const blocked = rows.find(r => !r.canDelete)?.deletionBlockReason || '';
  const deleteButton = $('#deleteSel');
  deleteButton.hidden = ro || rows.length === 0;
  deleteButton.disabled = !!blocked;
  deleteButton.title = blocked;
  $('#selDeleteReason').textContent = blocked;
  $('#selDeleteReason').hidden = !blocked || ro;
  $('#floatbar').classList.toggle('on', rows.length > 0);
  $('#floatbar').inert = !rows.length;
  $('#floatbar').classList.toggle('lifted', player.active);
  $$('.rec').forEach(el => { const on = selected.has(el.dataset.id); el.classList.toggle('sel', on); el.setAttribute('aria-selected', on); });
  $('#list').classList.toggle('selecting', rows.length > 0);
}

/* ---------- selection & actions ---------- */
function toggle(id, shift) {
  if (shift && anchorId) {
    const ids = visibleRows().map(r => r.id), a = ids.indexOf(anchorId), b = ids.indexOf(id);
    if (a >= 0 && b >= 0) { ids.slice(Math.min(a, b), Math.max(a, b) + 1).forEach(x => selected.add(x)); updateSelection(); return; }
  }
  selected.has(id) ? selected.delete(id) : selected.add(id);
  anchorId = id; updateSelection();
}
const rowById = id => state.rows.find(r => r.id === id);
function open(id, kind) { const r = rowById(id); if (!r || state.collection !== 'library') return; call(kind === 'transcript' || !r.hasMeeting ? 'open-transcript' : 'open-meeting', { id }); }

async function libraryAction(method, args) {
  try { await call(method, args); } catch { /* call() already displays the error. */ }
}

async function retryFailed(selection) {
  if (retrying || state?.collection !== 'library' || state.readOnly) return;
  const ids = selection.filter(id => rowById(id)?.canRetryFailed);
  if (!ids.length) return;
  retrying = true;
  updateSelection();
  try {
    if (await call('retry-failed', { ids })) selection.forEach(id => selected.delete(id));
  } catch { /* call() already displays the error. */ }
  finally { retrying = false; updateSelection(); }
}

function closeRowMenu(returnFocus = false) {
  if (!menuAnchor) return;
  const anchor = menuAnchor;
  const menu = $('#recMenu');
  menu.hidden = true;
  menu.classList.remove('on');
  anchor.setAttribute('aria-expanded', 'false');
  menuAnchor = null;
  if (returnFocus) anchor.focus();
}

function showRowMenu(anchor, r) {
  if (menuAnchor === anchor) { closeRowMenu(true); return; }
  closeRowMenu();
  const menu = $('#recMenu');
  menu.innerHTML = `
    ${state.collection === 'filtered' ? '<button type="button" role="menuitem" data-library-action="restore-transcribe">恢复并转写</button>' : ''}
    ${r.canRetryFailed ? `<button type="button" role="menuitem" data-library-action="retry-failed"${retrying ? ' disabled' : ''}>重试失败片段</button>` : ''}
    ${r.canRetranscribe ? '<button type="button" role="menuitem" data-library-action="retranscribe">重新转写</button>' : ''}
    ${r.canUndoTitle ? '<button type="button" role="menuitem" data-library-action="undo-title">恢复原标题</button>' : ''}
    <button type="button" role="menuitem" class="danger" data-library-action="delete"
      ${r.canDelete ? '' : 'disabled aria-describedby="rowDeleteReason"'}>删除</button>
    ${r.deletionBlockReason ? `<p class="label" id="rowDeleteReason">${esc(r.deletionBlockReason)}</p>` : ''}`;
  menuAnchor = anchor;
  anchor.setAttribute('aria-expanded', 'true');
  menu.dataset.recordingId = r.id;
  menu.hidden = false;
  menu.classList.add('on');
  const rect = anchor.getBoundingClientRect();
  menu.style.left = Math.max(8, Math.min(rect.right - menu.offsetWidth, innerWidth - menu.offsetWidth - 8)) + 'px';
  menu.style.top = Math.max(8, Math.min(rect.bottom + 6, innerHeight - menu.offsetHeight - 8)) + 'px';
  menu.querySelector('button:not(:disabled)')?.focus();
}

document.addEventListener('click', e => {
  const t = e.target;
  const menuAction = t.closest('[data-library-action]');
  if (menuAction) {
    const id = $('#recMenu').dataset.recordingId, method = menuAction.dataset.libraryAction;
    closeRowMenu(true);
    if (menuAction.disabled) return;
    if (method === 'retry-failed') void retryFailed([id]);
    else void libraryAction(method, method === 'delete' ? { ids: [id] } : { id });
    return;
  }
  if (!t.closest('#recMenu,[data-act="more"]')) closeRowMenu();
  const generic = t.closest('[data-call]');
  if (generic) { if (!generic.disabled) call(generic.dataset.call); return; }
  if (t.id === 'previousMinutes' && state?.previousMinutes) {
    const on = !previousOnly;
    setChip(on ? 2 : 0);
    previousOnly = on;
    selected.clear(); collapsed.clear(); anchorId = null;
    setFilterText('', true);
    renderNotes(state); renderList();
    $('#previousMinutes')?.focus({ preventScroll: true });
    return;
  }
  if (t.id === 'resetFilters') { setChip(0); setFilterText('', true); renderList(); return; }
  const day = t.closest('[data-day]');
  if (day) {
    const k = day.dataset.day;
    collapsed.has(k) ? collapsed.delete(k) : collapsed.add(k);
    renderList();
    $(`[data-day="${k}"]`).focus({ preventScroll: true });
    return;
  }
  const rec = t.closest('.rec');
  if (!rec) return;
  const act = t.closest('[data-act]');
  if (act) {
    if (act.dataset.act === 'play') { player.active && player.id === rec.dataset.id ? call('player', { cmd: 'toggle' }) : call('play', { id: rec.dataset.id }); }
    else if (act.dataset.act === 'more') showRowMenu(act, rowById(rec.dataset.id));
    else if (act.dataset.act === 'restore' || act.dataset.act === 'purge') libraryAction(act.dataset.act, { id: rec.dataset.id });
    else open(rec.dataset.id, act.dataset.act);
    return;
  }
  if (state.collection === 'deleted') return;
  rec.focus();
  toggle(rec.dataset.id, e.shiftKey);
});
document.addEventListener('dblclick', e => { const rec = e.target.closest('.rec'); if (rec && !e.target.closest('[data-act]')) open(rec.dataset.id); });

$('#startSel').onclick = async () => { const ids = [...selected]; await call('start', { ids }); selected.clear(); updateSelection(); };
$('#confirmSel').onclick = async () => { await call('confirm', { ids: [...selected] }); };
$('#retrySel').onclick = () => retryFailed([...selected]);
$('#mergeSel').onclick = async () => {
  if (merging || $('#mergeSel').disabled || $('#mergeSel').hidden) return;
  const ids = [...selected];
  merging = true;
  updateSelection();
  try {
    if (await call('merge', { ids })) ids.forEach(id => selected.delete(id));
  } catch { /* call already displayed the failure. */ }
  finally { merging = false; updateSelection(); }
};
$('#openSel').onclick = () => open([...selected][0]);
$('#deleteSel').onclick = () => libraryAction('delete', { ids: [...selected] });
$('#clearSel').onclick = () => { selected.clear(); updateSelection(); };
$('#autoSwitch').onclick = () => { if (state && !state.readOnly) call('auto', { on: state.autoRun !== true }); };

/* keyboard: ↑↓ move, Space select, Enter open, Ctrl+A select all, Esc clear */
document.addEventListener('keydown', e => {
  if (menuAnchor) {
    if (e.key === 'Escape') { closeRowMenu(true); e.preventDefault(); }
    else if (e.key === 'Tab') closeRowMenu();
    else if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      const entries = $$('#recMenu button:not(:disabled)');
      const index = entries.indexOf(document.activeElement);
      const offset = e.key === 'ArrowDown' ? 1 : -1;
      if (entries.length) entries[(index + offset + entries.length) % entries.length].focus();
      e.preventDefault();
    }
    return;
  }
  if (e.target.matches('input')) { if (e.key === 'Escape') { setFilterText('', true); if (state) renderList(); e.target.blur(); } return; }
  if (e.target.closest('button') || state?.collection === 'deleted') return;
  const recs = $$('.rec'), cur = document.activeElement?.closest?.('.rec'), i = recs.indexOf(cur);
  if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
    const next = recs[Math.max(0, Math.min(recs.length - 1, i < 0 ? 0 : i + (e.key === 'ArrowDown' ? 1 : -1)))];
    if (next) { next.focus(); next.scrollIntoView({ block: 'nearest' }); if (e.shiftKey && cur) toggle(next.dataset.id, false); }
    e.preventDefault();
  } else if (e.key === ' ' && cur) { toggle(cur.dataset.id, e.shiftKey); e.preventDefault(); }
  else if (e.key === 'Enter' && cur) { open(cur.dataset.id); e.preventDefault(); }
  else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'a') { visibleRows().forEach(r => selected.add(r.id)); updateSelection(); e.preventDefault(); }
  else if (e.key === 'Escape') { selected.clear(); updateSelection(); }
  else if (e.target === document.body && e.key === 'k' && player.active) { call('player', { cmd: 'toggle' }); }
});

/* filters */
function setChip(v, sync = true) {
  if (previousOnly) {
    previousOnly = false;
    if (state) renderNotes(state);
  }
  const collection = collectionFor(v);
  if (collectionFor(chip) !== collection) {
    selected.clear(); collapsed.clear(); anchorId = null;
    if (sync) libraryAction('set-collection', { collection });
  }
  chip = v;
  $$('[data-chip]').forEach(c => {
    const on = +c.dataset.chip === v;
    c.classList.toggle('on', on);
    c.setAttribute('aria-pressed', on);
  });
}
$$('[data-chip]').forEach(c => c.onclick = () => { if (state) { setChip(+c.dataset.chip); renderList(); } });
$('#page').addEventListener('scroll', () => closeRowMenu(), { passive: true });
window.addEventListener('resize', () => closeRowMenu());
function setFilterText(value, sync = false) {
  const input = $('#filterInput');
  if (input.value !== value) input.value = value;
  filterText = value.trim();
  if (sync && bridge.available) call('set-search', { text: value });
}
$('#filterInput').oninput = e => { setFilterText(e.target.value, true); if (state) renderList(); };
(() => {
  const btns = $$('#layoutSeg button');
  btns.forEach((b, i) => b.onclick = () => {
    btns.forEach(x => { x.classList.toggle('on', x === b); x.setAttribute('aria-pressed', String(x === b)); });
    flat = i === 1;
    if (state) renderList();
  });
})();

/* ---------- player ---------- */
const mmss = ms => { const s = Math.max(0, Math.floor((ms || 0) / 1000)); const h = Math.floor(s / 3600); const m = String(Math.floor(s / 60) % 60).padStart(2, '0'); const sec = String(s % 60).padStart(2, '0'); return h ? `${h}:${m}:${sec}` : `${m}:${sec}`; };
function renderPlayer(p) {
  const was = player; player = p;
  const bar = $('#player');
  bar.classList.toggle('on', p.active); bar.classList.toggle('opening', !!p.opening);
  $('#playerTitle').textContent = p.title || '';
  $('#playerTime').textContent = p.error ? p.error : p.opening ? '正在准备音频…' : `${mmss(p.positionMs)} / ${p.endMs ? mmss(p.endMs) : '--:--'}`;
  $('#trackFill').style.width = p.endMs ? Math.min(100, p.positionMs / p.endMs * 100) + '%' : '0';
  $('#playToggle').innerHTML = icon(p.playing ? 'pause' : 'play');
  $('#floatbar').classList.toggle('lifted', p.active);
  if (was.id !== p.id || was.active !== p.active || was.playing !== p.playing) {
    $$('.rec').forEach(el => {
      const on = p.active && p.id === el.dataset.id; el.classList.toggle('playing', on);
      const btn = $('[data-act=play]', el); if (btn) btn.innerHTML = icon(on && p.playing ? 'pause' : 'play');
    });
  }
}
$('#playToggle').onclick = () => call('player', { cmd: 'toggle' });
$('#playerClose').onclick = () => call('player', { cmd: 'stop' });
$('#playerOpen').onclick = () => player.id && open(player.id);
$('#track').onclick = e => { if (!player.endMs) return; const r = e.currentTarget.getBoundingClientRect(); call('player', { cmd: 'seek', ms: Math.round((e.clientX - r.left) / r.width * player.endMs) }); };
$('#track').onkeydown = e => { if (!player.endMs) return; const step = e.key === 'ArrowRight' ? 5000 : e.key === 'ArrowLeft' ? -5000 : 0; if (step) { call('player', { cmd: 'seek', ms: player.positionMs + step }); e.preventDefault(); } };

/* ---------- events from the app ---------- */
bridge.on('recordings', render);
bridge.on('scan-active', value => {
  scanActive = value.active;
  $('#scanBtn').disabled = state?.readOnly || scanActive;
  const importBtn = $('[data-call="import"]');
  if (importBtn) importBtn.disabled = scanActive;
});
bridge.on('player', renderPlayer);
bridge.on('search', s => { setFilterText(s.text || ''); if (state) renderList(); });
bridge.on('focus', f => {
  setChip(0, false);
  selected.clear(); f.ids.forEach(id => selected.add(id));
  setFilterText('', true);
  const show = () => {
    if (!state) return;
    for (const id of f.ids) { const r = rowById(id); if (r) collapsed.delete(r.week); }
    renderList();
    const first = $(`.rec[data-id="${f.ids[0]}"]`);
    if (first) { first.scrollIntoView({ block: 'center' }); f.ids.forEach(id => $(`.rec[data-id="${id}"]`)?.classList.add('flash')); first.focus(); }
  };
  show(); setTimeout(show, 600);
});
bridge.ready();

// Row density: compact by default, remembered on this computer.
(() => {
  const seg = document.getElementById('densitySeg');
  if (!seg) return;
  const apply = mode => {
    document.body.classList.toggle('compact', mode !== 'comfort');
    for (const b of seg.querySelectorAll('button')) {
      const on = b.dataset.density === (mode === 'comfort' ? 'comfort' : 'compact');
      b.classList.toggle('on', on); b.setAttribute('aria-pressed', on);
    }
  };
  let mode = 'compact';
  try { mode = localStorage.getItem('unmute.rec.density') || 'compact'; } catch { }
  apply(mode);
  seg.addEventListener('click', e => {
    const b = e.target.closest('button[data-density]'); if (!b) return;
    try { localStorage.setItem('unmute.rec.density', b.dataset.density); } catch { }
    apply(b.dataset.density);
  });
})();
