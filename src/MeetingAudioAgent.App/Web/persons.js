'use strict';

let selected = null;
let showingMe = true;
let readOnly = true;
let busy = false;
let aliases = [];
let reviewTargets = [];
let choosingSelf = false;
let loadedPerson = null;
let loadedSamplesFor = null;
let loadedHabitsFor = null;
const personGroups = {
  meetings: { title: '最近一起开的会', empty: '暂无有共同出席依据的会议' },
  fromThem: { title: '对方答应你的', empty: '暂无已确认的跟进' },
  fromYou: { title: '你答应对方的', empty: '暂无已确认的跟进' },
  topics: { title: '常聊话题' }
};
const personMoreDialog = $('#personMoreDialog');
let moreGroup = null, moreRevision = 0;

function showSection(samples) {
  $('#relationship').hidden = !showingMe && samples;
  $('#voiceSamples').hidden = !showingMe && !samples;
  for (const [button, active] of [[$('#showRelationship'), !samples], [$('#showVoiceSamples'), samples]]) {
    button.classList.toggle('on', active);
    button.setAttribute('aria-pressed', String(active));
  }
}
$('#showRelationship').onclick = () => showSection(false);
$('#showVoiceSamples').onclick = () => showSection(true);

function setIdentityChooser(show) {
  choosingSelf = show;
  $('#identitySetup').hidden = !showingMe || (selected && !show);
  $('#identityActions').hidden = readOnly;
  $('#personBody').hidden = !selected || (showingMe && show);
  $('#selfCancel').hidden = !selected;
}
$('#changeIdentity').onclick = () => {
  setIdentityChooser(true);
  $('#selfPick').focus();
};
$('#selfCancel').onclick = () => setIdentityChooser(false);
$('#selfSave').onclick = async () => {
  if (await call('choose-self', { personId: $('#selfPick').value })) setIdentityChooser(false);
};

function showAliasEditor(open) {
  $('#aliasForm').hidden = !open;
  $('#aliasList').hidden = open;
  if (open) {
    $('#aliasInput').value = aliases.join('\n');
    $('#aliasInput').focus();
  }
}
$('#editAliases').onclick = () => showAliasEditor(true);
$('#aliasCancel').onclick = () => { showAliasEditor(false); $('#editAliases').focus(); };
function profileAvatar(name, sampleCount) {
  const frame = document.createElement('span');
  frame.className = 'avatar-frame';
  frame.setAttribute('aria-hidden', 'true');
  frame.append(personAvatar(name));
  if (sampleCount > 0) frame.insertAdjacentHTML('beforeend', icon('wave'));
  return frame;
}

function voiceStatus(count) {
  return count ? `已登记声纹 · ${count} 条样本` : '未登记声纹';
}

$('#aliasForm').onsubmit = async event => {
  event.preventDefault();
  const values = $('#aliasInput').value.split(/\r?\n/).map(value => value.trim()).filter(Boolean);
  if (await call('save-aliases', { aliases: values })) {
    showAliasEditor(false);
    $('#editAliases').focus();
  }
};

function renderDirectory(others) {
  $('#peopleStatus').hidden = true;
  $('#peopleEmpty').hidden = others.length > 0;
  const focusedPerson = document.activeElement?.dataset.person;
  $('#peopleList').innerHTML = others.map(person => `<li><button type="button" data-person="${esc(person.id)}"
    aria-current="${person.id === selected}" aria-label="${esc(person.name)}，${voiceStatus(person.sampleCount)}">
    ${profileAvatar(person.name, person.sampleCount).outerHTML}<span>${esc(person.name)}</span></button></li>`).join('');
  if (focusedPerson) $$('#peopleList button').find(button => button.dataset.person === focusedPerson)?.focus({ preventScroll: true });
  enterList($('#peopleList'), 'li');
}

bridge.on('people', state => {
  const changed = (state.selected || null) !== selected || state.showingMe !== showingMe;
  selected = state.selected || null;
  showingMe = state.showingMe;
  readOnly = state.readOnly;
  aliases = state.aliases;
  $('.people-reader').classList.toggle('is-me', showingMe);
  $('#meCard').setAttribute('aria-current', String(showingMe));
  const self = state.persons.find(person => person.id === state.self);
  $('#meAvatar').replaceChildren(profileAvatar(self?.name || '我', self?.sampleCount));
  $('#meLabel').textContent = self?.name || '选择本人';
  $('#meTag').hidden = !self;
  $('#meCard').title = self ? voiceStatus(self.sampleCount) : '';
  $('#mePromised').textContent = state.promisedCount;
  $('#meWaiting').textContent = state.waitingCount;
  $('#meStats').hidden = !self;
  renderBadges(state.badges || [], state.outfits || [], state.outfit, state.allUnlocked, state);
  $('#meCard').hidden = false;
  $('#createPerson').hidden = readOnly;
  $('.person-header').hidden = !selected;
  $('#personControls').hidden = !selected;
  $('#personManagement').hidden = readOnly;
  $('#personSections').hidden = showingMe;
  $('#mySettings').hidden = !showingMe || !selected;
  $('[data-person-action="reminder-settings"]').hidden = readOnly;
  $('#changeIdentity').hidden = !showingMe;
  $('#editAliases').hidden = readOnly;
  $('#myHabits').hidden = !showingMe;
  $('#aliasList').innerHTML = aliases.length ? aliases.map(alias => `<span class="person-alias selectable">${esc(alias)}</span>`).join('') : '暂无别名';
  if (changed) {
    $('#personManagement').open = false;
    if (personMoreDialog.open) personMoreDialog.close();
    showAliasEditor(false);
    showSection(false);
    $('#relationshipSummary').hidden = true;
    $('#quickVoice').hidden = true;
    $('.people-page').scrollTop = 0;
  }
  const selectPerson = state.persons.find(person => person.id === selected);
  $('#personName').textContent = selectPerson?.name || '我的档案';
  $('#personName').title = selectPerson && !showingMe ? voiceStatus(selectPerson.sampleCount) : '';
  $('#personIdentity').hidden = showingMe || !selectPerson;
  if (selectPerson && !showingMe)
    $('#selectedAvatar').replaceChildren(profileAvatar(selectPerson.name, selectPerson.sampleCount));
  renderDirectory(state.persons.filter(person => person.id !== state.self));
  $('#selfPick').innerHTML = `<option value="">选择人物</option>${state.persons.map(person => `<option value="${esc(person.id)}">${esc(person.name)}</option>`).join('')}`;
  $('#selfPick').value = state.self || '';
  $('#selfSave').disabled = !$('#selfPick').value || $('#selfPick').value === state.self;
  $('#selfPick').onchange = () => { $('#selfSave').disabled = !$('#selfPick').value || $('#selfPick').value === state.self; };
  setIdentityChooser(!changed && choosingSelf);
  const targets = state.persons.filter(person => person.id !== selected);
  reviewTargets = targets;
  $('#mergeControls').hidden = targets.length === 0;
  $('#mergeTarget').innerHTML = `<option value="">选择合并目标</option>${targets.map(person => `<option value="${esc(person.id)}">${esc(person.name)}</option>`).join('')}`;
  if (!selectPerson || loadedPerson !== selected) {
    const message = showingMe ? '正在读取跟进…' : '正在读取相处记忆…';
    $('#relationship').innerHTML = `${loadingList(message)}`;
  }
  $('#relationship').setAttribute('aria-label', showingMe ? '我的承诺' : '相处记忆');
  if (!selectPerson || loadedSamplesFor !== selected)
    $('#voiceSamples').innerHTML = selectPerson ? loadingList('正在读取声音样本…') : '';
  if (showingMe && loadedHabitsFor !== selected) {
    $('#habitsList').replaceChildren();
    habitStatus('正在读取习惯…');
  }
  if (changed && !selectPerson && showingMe) showSection(false);
});

function factLink(fact, args, label, style) {
  return `<button type="button" class="${style}" data-memory-evidence="${esc(fact.id)}" ${args}>${esc(label)}</button>`;
}
function factRow(fact) {
  const evidence = fact.evidence || [];
  const opening = evidence.length ? 'data-source="0"' : '';
  const title = fact.text;
  const heading = (evidence.length || fact.canOpenMeeting)
    ? factLink(fact, opening, title, 'person-fact-title')
    : `<span class="person-fact-title">${esc(title)}</span>`;
  const meta = [fact.time ? `<span>${esc(fact.time)}</span>` : '', fact.state ? `<span class="fact-state">${esc(fact.state)}</span>` : ''].join('');
  const sources = evidence.length ? `<div class="fact-sources" hidden>${evidence.map((source, index) =>
    `<div class="source-quote"><p>${[source.title, source.time, source.offset, source.speaker].filter(Boolean).map(esc).join(' · ')}</p>` +
    (source.text ? `<blockquote>${esc(source.text)}</blockquote>` : '') +
    factLink(fact, `data-source="${index}"`, source.isQuote ? '打开原话' : '打开会议', 'btn text sm') + '</div>').join('')}</div>` : '';
  const canRemove = !readOnly && !showingMe;
  const menu = evidence.length || canRemove ? `<details class="fact-menu">
    <summary data-memory-menu aria-label="记忆操作，${esc(title)}">⋯</summary>
    <div class="fact-menu-options">
      ${evidence.length ? '<button type="button" data-memory-sources aria-expanded="false">依据</button>' : ''}
      ${canRemove ? `<button type="button" data-memory-delete="${esc(fact.id)}" aria-label="删除记忆，${esc(title)}">删除</button>` : ''}
    </div></details>` : '';
  return `<li class="person-fact" data-fact="${esc(fact.id)}">
    <div class="fact-row"><div>${heading}${meta ? `<div class="fact-meta muted">${meta}</div>` : ''}</div>${menu}</div>
    ${sources}</li>`;
}
function groupTitle(group) {
  if (showingMe && group === 'fromYou') return '我答应的事';
  if (showingMe && group === 'fromThem') return '别人答应我的事';
  return personGroups[group].title;
}
function section(group, data) {
  const title = groupTitle(group), empty = personGroups[group].empty;
  return `<section class="person-section" data-person-group="${group}">
    <div class="person-group-head"><h2>${title}</h2>
      ${data.count > data.rows.length ? `<button type="button" class="btn text sm" data-person-more="${group}" aria-haspopup="dialog" aria-controls="personMoreDialog" aria-label="${title}，更多">更多 ›</button>` : ''}</div>
    ${data.rows.length ? `<ul class="person-memory-list">${data.rows.map(factRow).join('')}</ul>` : empty ? `<p class="muted">${empty}</p>` : ''}</section>`;
}
function renderSummary(state) {
  const summary = $('#relationshipSummary');
  summary.hidden = !state.memoryEnabled;
  if (summary.hidden) return;
  const last = state.lastMet;
  const meeting = last?.canOpenMeeting ? factLink(last, '', last.text, 'person-summary-link') : esc(last?.text || '暂无记录');
  const task = state.fromYou.rows[0] || state.fromThem.rows[0];
  const commitment = task?.evidence.length ? factLink(task, 'data-source="0"', task.text, 'person-summary-link') : esc(task?.text || '暂无已确认的跟进');
  const date = last?.time ? `<span class="person-meta">${esc(last.time)}</span>` : '';
  const decided = (state.lastDecided || []).length
    ? `<div><span class="person-meta">上次聊到</span><strong>${state.lastDecided.map(esc).join('；')}</strong></div>` : '';
  summary.innerHTML = `<div><span class="person-meta">最近共同会议</span><strong>${meeting}</strong>${date}</div>
    ${decided}<div><span class="person-meta">共同事项</span><strong>${commitment}</strong></div>`;
}

async function loadMore(group) {
  const revision = ++moreRevision;
  const status = $('#personMoreStatus'), list = $('#personMoreList');
  list.replaceChildren();
  status.innerHTML = loadingList('正在读取记录…');
  status.hidden = false;
  try {
    const rows = await bridge.call('memory-more', { id: selected, group });
    if (!personMoreDialog.open || revision !== moreRevision) return;
    list.innerHTML = (rows || []).map(factRow).join('');
    status.textContent = '暂无记录';
    status.hidden = !!rows?.length;
  } catch (error) {
    if (personMoreDialog.open && revision === moreRevision) {
      status.textContent = '未能读取记录。请关闭后重新打开。' + error.message;
      status.hidden = false;
    }
  }
}
function openMore(group) {
  moreGroup = group;
  $('#personMoreTitle').textContent = groupTitle(group);
  if (!personMoreDialog.open) personMoreDialog.showModal();
  loadMore(group);
}
$('#personMoreClose').onclick = () => personMoreDialog.close();

$('#learningClose').onclick = () => $('#learningDialog').close();
$('#learningOpen').onclick = showLearningEvents;
async function showLearningEvents() {
  const body = $('#learningList');
  body.textContent = '正在读取…';
  if (!$('#learningDialog').open) $('#learningDialog').showModal();
  try {
    const events = await bridge.call('learning-log', {});
    const metric = (label, n) => Number.isFinite(n) ? ' · ' + label + ' ' + n.toFixed(2) : '';
    const seen = new Set();
    const reset = (item, index) => {
      if (!item.preview || readOnly || seen.has(item.name)) return '';
      seen.add(item.name);
      return '<button type="button" class="btn plain sm" data-reset-preview="' + index + '">重置此人模拟</button>';
    };
    body.innerHTML = (events || []).map((e, index) => `<section class="tidy-card">
      <strong>${e.preview ? '模拟 · ' : ''}${esc(e.name)} · ${esc(e.result)}</strong>
      <p class="muted">${esc(e.when)} · ${esc(e.platform)} · ${esc(e.meeting)}</p>
      <p class="muted">${metric('两段相似度', e.pairScore) + metric('参考相似度', e.referenceScore) + metric('分差', e.margin)}</p>
      ${reset(e, index)}
    </section>`).join('') || '<p class="muted">暂无记录。开启自动标注与声纹学习后，转写完成时会评估符合条件的发言。</p>';
    if (!readOnly) {
      body.insertAdjacentHTML('beforeend', '<p class="muted">重置只清除本次启动的模拟样本、冲突和记录，不改变人物档案及正式声纹。</p><button type="button" class="btn plain sm" data-reset-preview="all">重置全部模拟</button>');
      for (const button of body.querySelectorAll('[data-reset-preview]')) {
        button.onclick = async () => {
          const key = button.dataset.resetPreview;
          if (button.dataset.armed !== '1') {
            button.dataset.armed = '1';
            button.textContent = key === 'all' ? '确认重置全部模拟' : '确认重置此人模拟';
            return;
          }
          button.disabled = true;
          try {
            await bridge.call('reset-learning-preview', key === 'all' ? { scope: 'all' } : { name: events[Number(key)].name });
            if ($('#learningDialog').open) await showLearningEvents();
          } catch (error) { button.disabled = false; button.textContent = error.message; }
        };
      }
    }
  } catch (error) { body.textContent = error.message; }
}

function renderSamples(samples, state) {
  const usable = samples.filter(s => !s.isPaused && s.compatible);
  const manual = usable.filter(s => !s.automatic).length;
  const status = manual ? '人工确认' : usable.some(s => s.verified) ? '跨场已验证'
    : samples.some(s => s.isMeetingCandidate) ? '等待跨场验证' : usable.length ? '已有声音样本' : '暂无可用声纹';
  $('#voiceSamples').innerHTML = `<div class="sample-toolbar"><h2>声音样本（共 ${samples.length}，可参与匹配 ${samples.filter(s => !s.isPaused && s.compatible).length}）</h2>
    ${!readOnly ? '<button class="btn plain sm" data-person-action="backup">备份声音资料</button>' : ''}</div>`
    + `<div class="people-actions"><strong>${status}</strong><span class="muted">人工 ${manual} 份 · 自动 ${usable.length - manual} 份</span>
        ${!readOnly && state.canLearn ? `<button class="btn text sm" data-person-action="${state.learningPaused ? 'resume-learning' : 'pause-learning'}">${state.learningPaused ? '恢复自动学习' : '暂停自动学习'}</button>` : ''}</div>`
    + (samples.length ? samples.map(sample => `<section class="sample-row" data-sample-id="${esc(sample.id)}">
        <h2>${esc(sample.when || '注册时间未确认')}</h2>
        <p class="muted">${esc(sample.source)}</p>
        ${sample.isMeetingCandidate ? '<strong>候选 · </strong>' : sample.isPaused ? '<strong>已暂停使用</strong>' : sample.supplement ? '<strong>自动补样 · </strong>' : ''} ${esc(sample.reviewReason || '')}
        <p data-corrections hidden></p>
        <details class="muted"><summary>样本详情</summary><p>本地模型版本 ${esc(sample.modelVersion)}</p><p>${esc(sample.source)}</p><p style="white-space:pre-line">${esc(sample.provenance)}</p>${sample.reviewHistory ? `<p style="white-space:pre-line">复核记录<br>${esc(sample.reviewHistory)}</p>` : ''}</details>
        <div class="people-actions"><button class="btn tint sm" data-person-action="play-sample">试听</button>
          <button class="btn plain sm" data-person-action="stop-sample" hidden>停止试听</button>
          ${!readOnly ? `<button class="btn plain sm" data-person-action="${sample.isPaused ? 'resume-sample' : 'pause-sample'}">${sample.isPaused ? '确认归属并启用' : '暂停使用'}</button>
            <button class="btn text sm" data-person-action="remove-sample">删除样本</button>
            <details><summary>更正样本人物</summary><label>试听确认整份样本属于 <select class="sample-owner"><option value="">选择人物</option>${reviewTargets.map(p => `<option value="${esc(p.id)}">${esc(p.name)}</option>`).join('')}</select></label>
            <button class="btn plain sm" data-person-action="transfer-sample">更正并暂停</button></details>` : ''}</div></section>`).join('')
      : '<p class="muted">此人物暂无声音样本。可在原始转写中确认人物归属。</p>');
}
function updatePlayback(id) {
  const quickPlay = $('#quickPlay');
  const playingQuickSample = !!id && $('#quickVoice').dataset.sampleId === id;
  quickPlay.dataset.personAction = playingQuickSample ? 'stop-sample' : 'play-sample';
  $('use', quickPlay).setAttribute('href', playingQuickSample ? '#i-stop' : '#i-play');
  $('span', quickPlay).textContent = playingQuickSample ? '停止试听' : '试听声音样本';
  $$('.sample-row').forEach(row => {
    const playing = row.dataset.sampleId === id;
    $('[data-person-action="play-sample"]', row).hidden = playing;
    $('[data-person-action="stop-sample"]', row).hidden = !playing;
  });
}

bridge.on('person', state => {
  if (state.id !== selected || showingMe) return;
  loadedPerson = state.id;
  renderSummary(state);
  $('#relationship').innerHTML = state.memoryEnabled
    ? Object.keys(personGroups).map(group => section(group, state[group])).join('')
    : '<p class="muted">已关闭相处记忆。可在设置的「个人助理」中开启。</p>';
  if (personMoreDialog.open) {
    if (state.memoryEnabled) loadMore(moreGroup);
    else personMoreDialog.close();
  }
});
bridge.on('my-promises', state => {
  if (state.id !== selected || !showingMe) return;
  loadedPerson = state.id;
  $('#relationship').innerHTML = section('fromYou', state.fromYou) + section('fromThem', state.fromThem);
  if (personMoreDialog.open) loadMore(moreGroup);
});
bridge.on('voice-samples', state => {
  if (state.id !== selected) return;
  loadedSamplesFor = state.id;
  renderSamples(state.samples, state);
  const quickVoice = $('#quickVoice');
  quickVoice.hidden = showingMe || !state.samples.length;
  quickVoice.dataset.sampleId = state.samples[0]?.id || '';
  $('[data-person-action="pause-sample"]', quickVoice).hidden = readOnly || !!state.samples[0]?.isPaused;
  updatePlayback(state.playing);
});
bridge.on('voice-sample-review', state => {
  if (state.id !== selected || loadedSamplesFor !== selected) return;
  for (const row of $$('#voiceSamples .sample-row')) {
    const count = state.corrections[row.dataset.sampleId] || 0;
    const hint = $('[data-corrections]', row);
    hint.hidden = count < 2;
    if (!hint.hidden) hint.textContent = `建议复听 · ${count} 份独立录音发生过识别纠正`;
  }
  if (!readOnly && state.candidates?.length) {
    const recommendations = document.createElement('section');
    recommendations.innerHTML = '<h2>其他录音的补样候选</h2><p class="muted">打开原句试听，确认人物后可补样。</p>'
      + state.candidates.map(c => `<p><button class="btn text sm" data-enrollment-line="${esc(c.utteranceId)}">${esc(c.meeting)} · ${Math.floor(c.startMs / 1000)} 秒</button> ${esc(c.text.slice(0, 80))}</p>`).join('');
    $('#voiceSamples').append(recommendations);
  }
});
bridge.on('person-unavailable', state => {
  if (state.id !== selected) return;
  $('#relationshipSummary').hidden = true;
  $('#relationship').textContent = '未能读取相处记忆。请刷新档案。';
  toast(state.message, null, 'error');
});
bridge.on('samples-unavailable', state => {
  if (state.id !== selected) return;
  if (!state.samplesPublished) {
    $('#quickVoice').hidden = true;
    $('#voiceSamples').textContent = '未能读取声音样本。请刷新档案。';
  }
  toast(state.message, null, 'error');
});
bridge.on('sample-playback', state => {
  updatePlayback(state.id);
  if (state.error) toast(state.error, null, 'error');
});

async function call(method, args) {
  const navigation = method === 'select' || method === 'open-me' || method === 'memory-evidence';
  if (!navigation && busy) return false;
  if (!navigation) busy = true;
  try {
    const message = await bridge.call(method, { id: selected, ...args });
    if (message) toast(message);
    return true;
  } catch (error) {
    toast(error.message, null, 'error');
    return false;
  } finally { if (!navigation) busy = false; }
}
document.addEventListener('click', event => {
  const activeMenu = event.target.closest('.fact-menu');
  $$('.fact-menu[open]').forEach(menu => { if (menu !== activeMenu) menu.open = false; });
  const trigger = event.target.closest('[data-memory-menu]');
  if (trigger) {
    const boundary = trigger.closest('dialog')?.getBoundingClientRect().bottom ?? innerHeight;
    activeMenu.classList.toggle('up', trigger.getBoundingClientRect().bottom + 82 > boundary);
    return;
  }
  const more = event.target.closest('[data-person-more]');
  if (more) { openMore(more.dataset.personMore); return; }
  const sources = event.target.closest('[data-memory-sources]');
  if (sources) {
    const panel = $('.fact-sources', sources.closest('.person-fact'));
    panel.hidden = !panel.hidden;
    sources.setAttribute('aria-expanded', String(!panel.hidden));
    activeMenu.open = false;
    (panel.hidden ? $('summary', activeMenu) : $('button', panel)).focus();
    return;
  }
  const person = event.target.closest('[data-person]');
  if (person) { call('select', { id: person.dataset.person }); return; }
  const evidence = event.target.closest('[data-memory-evidence]');
  if (evidence) {
    if (personMoreDialog.open) personMoreDialog.close();
    call('memory-evidence', { fact: evidence.dataset.memoryEvidence, source: evidence.dataset.source });
    return;
  }
  const forget = event.target.closest('[data-memory-delete]');
  if (forget) { activeMenu.open = false; call('memory-delete', { fact: forget.dataset.memoryDelete }); return; }
  const candidate = event.target.closest('[data-enrollment-line]');
  if (candidate) { call('open-enrollment-candidate', { line: candidate.dataset.enrollmentLine }); return; }
  const action = event.target.closest('[data-person-action]');
  if (!action) return;
  const method = action.dataset.personAction;
  const args = method === 'merge' ? { target: $('#mergeTarget').value } : { sample: action.closest('[data-sample-id]')?.dataset.sampleId };
  if (method === 'transfer-sample') args.target = action.closest('.sample-row').querySelector('.sample-owner').value;
  call(method, args);
});
document.addEventListener('keydown', event => {
  if (event.key !== 'Escape') return;
  const menu = $('.fact-menu[open]');
  if (!menu) return;
  event.preventDefault();
  menu.open = false;
  $('summary', menu).focus();
});

function habitStatus(message = '') {
  $('#habitsStatus').textContent = message;
  $('#habitsStatus').hidden = !message;
}
function renderHabits(view) {
  const expanded = new Set($$('#habitsList [aria-expanded=true]').map(button => button.closest('[data-habit-id]').dataset.habitId));
  $('#habitsList').innerHTML = view.habits.map((habit, index) => {
    const open = expanded.has(habit.id), evidenceId = `habitEvidence-${index}`;
    return `<article class="habit-card" data-habit-id="${esc(habit.id)}">
      <p class="habit-text selectable">${esc(habit.text)}</p>
      <div class="habit-actions">
        <button type="button" class="btn text sm" data-habit-evidence aria-expanded="${open}" aria-controls="${evidenceId}">依据 ${habit.rows.length} 条 ${open ? '⌄' : '›'}</button>
        <span class="grow"></span>
        ${view.readOnly ? '' : '<button type="button" class="btn text sm" data-habit-action="delete">删除</button><button type="button" class="btn text sm" data-habit-action="suppress">别再提</button>'}
      </div>
      <ol class="habit-evidence" id="${evidenceId}"${open ? '' : ' hidden'}>${habit.rows.map(row => `
        <li class="habit-evidence-row">
          <dl class="habit-fields selectable">
            <div><dt>事项</dt><dd>${esc(row.item)}</dd></div>
            <div><dt>${esc(row.timeLabel)}</dt><dd>${esc(row.time || '待确认')}</dd></div>
            <div><dt>会议</dt><dd>${esc(row.meetingTitle)}${row.when ? `<time>${esc(row.when)}</time>` : ''}</dd></div>
            <div><dt>发言人</dt><dd>${esc(row.speaker || '未标注')}</dd></div>
          </dl>
          <blockquote class="selectable">${esc(row.text)}</blockquote>
          <button type="button" class="btn text sm" data-habit-source="${row.source}" data-habit-sample="${row.sample}">${row.canOpenQuote ? '查看原话' : '打开纪要'}</button>
        </li>`).join('')}</ol>
    </article>`;
  }).join('');
  habitStatus(!view.enabled ? '已关闭习惯记忆。可在设置的「个人助理」中开启。'
    : !view.habits.length ? '目前还没有形成习惯的依据。' : '');
}
bridge.on('my-habits', state => {
  if (!showingMe || state.id !== selected) return;
  loadedHabitsFor = state.id;
  renderHabits(state.habits);
});
bridge.on('habits-unavailable', state => {
  if (state.id === selected && showingMe) habitStatus('未能读取习惯：' + state.message);
});
$('#habitsList').onclick = async event => {
  const card = event.target.closest('[data-habit-id]');
  if (!card) return;
  const habit = card.dataset.habitId;
  const disclosure = event.target.closest('[data-habit-evidence]');
  if (disclosure) {
    const rows = document.getElementById(disclosure.getAttribute('aria-controls'));
    const open = rows.hidden;
    rows.hidden = !open;
    disclosure.setAttribute('aria-expanded', String(open));
    disclosure.textContent = `依据 ${rows.children.length} 条 ${open ? '⌄' : '›'}`;
    return;
  }
  const source = event.target.closest('[data-habit-source]');
  if (source) {
    await call('habit-open-source', { habit, sample: Number(source.dataset.habitSample), source: Number(source.dataset.habitSource) });
    return;
  }
  const action = event.target.closest('[data-habit-action]');
  if (!action || busy) return;
  await call('habit-' + action.dataset.habitAction, { habit });
};

bridge.ready();

// Milestones and unlockable Pip headset colors, shown quietly under the Me card.
function renderBadges(badges, outfits, current, allUnlocked, extra = {}) {
  const covers = extra.covers || [], firsts = extra.firsts || [], stickers = extra.stickers || [];
  let box = document.getElementById('meBadges');
  if (!box) {
    box = document.createElement('div'); box.id = 'meBadges'; box.className = 'me-badges';
    document.getElementById('meCard').after(box);
  }
  box.hidden = !badges.length && !outfits.length;
  box.innerHTML = `${badges.length ? `<div class="badge-row">${badges.map(b => `<span class="badge" title="${esc(b.detail)}">${esc(b.title)}</span>`).join('')}</div>` : ''}
    <div class="outfit-row"><span class="outfit-label"${allUnlocked ? '' : ' data-unlock-open'}>Pip 耳机</span>${outfits.map(o => {
      // An earned color says where it came from; a locked one says how to earn it.
      const tip = o.unlocked ? (o.source ? `${o.name}：${o.source}` : o.name) : `${o.name}：${o.hint}`;
      return `<button type="button" class="outfit${o.key === current ? ' on' : ''}" data-outfit="${esc(o.key)}" style="--c:${esc(o.color)}" ${o.unlocked ? '' : 'disabled'} title="${esc(tip)}" aria-label="${esc(o.name)}${o.unlocked ? '' : '（未解锁）'}"></button>`;
    }).join('')}
    ${allUnlocked ? '' : `<form class="unlock-form" data-unlock-form hidden><input type="password" autocomplete="off" placeholder="管理员口令" aria-label="管理员口令"><button class="btn plain sm">解锁</button></form>`}</div>
    ${covers.length ? `<div class="outfit-row"><span class="outfit-label">Pip 笔记本</span>${covers.map(c => {
      const tip = c.unlocked ? `${c.name}：${c.source}` : `${c.name}：${c.hint}`;
      return `<button type="button" class="cover${c.key === extra.cover ? ' on' : ''}" data-cover="${esc(c.key)}" data-kind="${esc(c.key)}" style="--c:${esc(c.color)}" ${c.unlocked ? '' : 'disabled'} title="${esc(tip)}" aria-label="${esc(c.name)}${c.unlocked ? '' : '（未解锁）'}"></button>`;
    }).join('')}</div>` : ''}
    <form class="birthday-row" data-birthday-form title="填了生日，Pip 会在那天戴上纸帽"><label class="outfit-label" for="pipBirthday">生日</label>
      <input id="pipBirthday" inputmode="numeric" maxlength="5" placeholder="月-日" value="${esc(extra.birthday || '')}" ${extra.readOnly ? 'disabled' : ''} aria-label="生日（月-日）"></form>
    ${stickers.length ? `<div class="sticker-row" aria-label="话题贴纸"><span class="outfit-label">话题贴纸</span>${stickers.map(s =>
      `<span class="sticker lv${s.level}" title="聊过 ${s.meetings} 场${s.level < 3 ? `，${s.level === 1 ? 5 : 10} 场会更亮` : ''}">${esc(s.label)}</span>`).join('')}</div>` : ''}
    ${firsts.length ? `<div class="firsts-row">${firsts.map(f => `<button type="button" class="first-card" data-first-meeting="${esc(f.meeting)}" title="打开这场会">
      <span class="first-title">${esc(f.title)}</span><span class="first-date">${esc(f.date)}</span><span class="first-meeting">${esc(f.meetingTitle)}</span></button>`).join('')}</div>` : ''}`;
}
document.addEventListener('click', e => {
  const c = e.target.closest('[data-cover]');
  if (c && !c.disabled) { void bridge.call('cover', { key: c.dataset.cover }).catch(err => toast(err.message, null, 'error')); return; }
  const f = e.target.closest('[data-first-meeting]');
  if (f) void bridge.call('open-meeting', { id: f.dataset.firstMeeting }).catch(err => toast(err.message, null, 'error'));
});
// Saved when the field loses focus or on Enter; an empty field clears the birthday.
function saveBirthday(input) {
  if (input.disabled || input.value === (input.defaultValue || '')) return;
  void bridge.call('birthday', { value: input.value.trim() }).catch(err => { input.value = input.defaultValue; toast(err.message, null, 'error'); });
}
document.addEventListener('focusout', e => { if (e.target.id === 'pipBirthday') saveBirthday(e.target); });
document.addEventListener('submit', e => {
  if (!e.target.closest('[data-birthday-form]')) return;
  e.preventDefault(); saveBirthday(e.target.querySelector('input'));
});
document.addEventListener('click', e => {
  const b = e.target.closest('[data-outfit]');
  if (!b || b.disabled) return;
  void bridge.call('outfit', { key: b.dataset.outfit }).catch(err => toast(err.message, null, 'error'));
});

// The administrator passcode is for testing; it stays out of sight behind a double-click on the label.
document.addEventListener('dblclick', e => {
  if (!e.target.closest('[data-unlock-open]')) return;
  const form = document.querySelector('[data-unlock-form]');
  form.hidden = false; form.querySelector('input').focus();
});
document.addEventListener('submit', e => {
  const form = e.target.closest('[data-unlock-form]'); if (!form) return;
  e.preventDefault();
  const input = form.querySelector('input');
  bridge.call('unlock', { code: input.value }).then(() => toast('已解锁全部内容'), err => { input.value = ''; toast(err.message, null, 'error'); });
});
