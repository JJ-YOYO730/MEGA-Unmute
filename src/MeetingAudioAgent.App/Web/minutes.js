(() => {
  'use strict';

  const page = $('#minutes-scroll');
  const reader = $('#minutes-document');
  const more = $('#minutes-more');
  const menu = $('#minutes-menu');
  const exportButton = $('#minutes-export');
  const exportMenu = $('#minutes-export-menu');
  const drawer = $('#minutes-evidence');
  const scrim = $('#minutes-evidence-scrim');
  const closeButton = $('#minutes-evidence-close');
  const play = $('#minutes-play');
  const jump = $('#minutes-jump');
  const sidebar = $('#minutes-sidebar');
  const updated = $('#minutes-updated');
  const history = $('#minutes-history');
  const versions = $('#minutes-versions');
  const nameTooltip = $('#minutes-name-tooltip');
  const player = $('#minutes-player'), seek = $('#player-seek');
  let playbackRequest = 0, playbackTimer, playbackTrigger, paused = false, rate = 1;
  const positions = new Map();
  const reportedRevisions = new Set();
  const stateLabels = {
    loading: '正在读取纪要',
    generating: '正在整理会议',
    failed: '纪要整理未完成',
    empty: '还没有会议纪要'
  };
  const evidenceLabels = { decision: '结论', action: '行动项', owner: '负责人', commitment: '承诺' };
  const genericSubjects = new Set(['相关讨论', '其他讨论', '一般讨论', '会议讨论', '讨论', '分段讨论记录']);

  let state;
  let documentKey;
  let headingKey;
  let layoutKey;
  let focusKey;
  let historyKey;
  let updateTimer;
  let tooltipTarget;
  let activeEvidence;
  let actionPending = false;
  let speakerReviewKey;
  let speakerReviewSaving = false;
  let speakerReviewExpanded = false;
  let currentMeeting;
  let rhythmKey;
  let highlightedSpeaker;

  function element(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text != null) node.textContent = text;
    return node;
  }

  function writeOptional(selector, text) {
    const node = $(selector);
    node.textContent = text || '';
    node.hidden = !text;
  }

  const chunkPrefix = /^片段\s*\d+\s*·?\s*/u;
  const unnamedSpeaker = /^(?:(?:未知|未识别|未命名)?(?:说话人|发言人|讲话者)\s*(?:S?(\d+)|未确认|待确认)?|未知身份|未知)$/u;
  function unnamedAvatarText(name) {
    if (!name) return '?';
    const label = name.replace(chunkPrefix, '');
    const match = unnamedSpeaker.exec(label);
    if (match) return match[1] ? String(Number(match[1])) : '?';
    return label !== name && label.startsWith('说话人') ? '?' : null;
  }
  function minutesAvatar(name, fallback = '未确认发言人') {
    const face = personAvatar(name || '');
    const unknown = unnamedAvatarText(name);
    if (unknown != null) {
      face.classList.add('unknown');
      face.textContent = unknown;
      face.title = name || fallback;
    }
    return face;
  }

  // The existing minutes template uses short **emphasis**. Everything else stays text.
  function rich(node, text, path) {
    if (!text) return node;
    const links = state?.nameLinks?.[path] || [];
    // Older minutes may still carry speaker codes after names, e.g. “姓名（S01）”; hide them when no name offsets depend on the text.
    if (!links.length) text = text.replace(/[（(]S\d{2}[）)]/g, '');
    const appendText = (target, start, end) => {
      for (const link of links) {
        if (link.start < start || link.start + link.length > end || text.slice(link.start, link.start + link.length) !== link.name) continue;
        const name = element('span', 'minutes-linked-name', link.name);
        name.dataset.original = link.original;
        target.append(text.slice(start, link.start), name);
        start = link.start + link.length;
      }
      target.append(text.slice(start, end));
    };
    let offset = 0;
    for (const match of text.matchAll(/\*\*([^*\n]{1,24})\*\*/g)) {
      appendText(node, offset, match.index);
      const emphasized = element('strong');
      appendText(emphasized, match.index + 2, match.index + match[0].length - 2);
      node.append(emphasized);
      offset = match.index + match[0].length;
    }
    appendText(node, offset, text.length);
    return node;
  }

  function visibleKey(text) {
    return text.replace(/\*\*([^*\n]{1,24})\*\*/g, '$1').normalize('NFKC').replace(/\s+/g, ' ').trim();
  }

  function displayLead(lead) {
    const match = /^本次讨论涉及([^，,。！？；;\n]*)([\s\S]*)$/.exec(lead);
    if (!match) return lead;

    const subjects = new Map();
    for (const subject of match[1].split('、')) {
      const key = visibleKey(subject).toLowerCase();
      if (key && !genericSubjects.has(key) && !subjects.has(key)) subjects.set(key, subject.trim());
    }
    const tail = match[2];
    return subjects.size
      ? `本次讨论涉及${[...subjects.values()].join('、')}${tail}`
      : tail.replace(/^[，,。！？；;\s]+/, '');
  }

  function section(title, id, path) {
    const region = element('section', 'minutes-section');
    region.id = id;
    region.append(rich(element('h2'), title, path));
    return region;
  }

  function evidenceRow(evidence, kind, index, text, { label, claim, path } = {}) {
    const linked = evidence?.[kind]?.has(index);
    const row = linked ? element('button', 'minutes-anchor') : element('span', 'minutes-no-evidence');
    if (kind === 'owner') row.classList.add('minutes-owner');
    row.dataset.index = index;
    const content = element('span', 'minutes-anchor-text');
    if (label) content.append(rich(element('span', 'minutes-discussion-label'), label));
    row.append(rich(content, text, path));

    if (!linked) {
      row.dataset.kind = kind;
      if (evidence) row.title = '未找到原话';
      return row;
    }
    row.type = 'button';
    row.dataset.evidence = kind;
    row.dataset.text = text;
    if (claim) row.dataset.claim = claim;
    row.setAttribute('aria-controls', drawer.id);
    row.setAttribute('aria-expanded', 'false');
    row.setAttribute('aria-haspopup', 'dialog');
    row.title = '查看会议原话';
    const cue = element('span', 'minutes-evidence-icon');
    cue.innerHTML = icon('quote');
    row.append(cue);
    return row;
  }

  function listOf(values, path) {
    const list = element('ul');
    values.forEach((value, index) => list.append(rich(element('li'), value, `${path}/${index}`)));
    return list;
  }

  function decisions(data, evidence) {
    const region = section('结论与决定', 'minutes-decisions');
    const lead = state.nameLinks?.lead?.length ? data.lead : displayLead(data.lead);
    if (lead) region.append(rich(element('p', 'minutes-brief'), lead, 'lead'));
    if (!data.decisions.length) {
      region.append(element('p', 'minutes-secondary', '未记录明确决定。'));
      return region;
    }
    const rows = element('ol');
    data.decisions.forEach((decision, index) => {
      const row = element('li');
      const path = `decisions/${index}`;
      if (decision.outcome) row.append(evidenceRow(evidence, 'decision', index, decision.outcome, { path: `${path}/outcome` }));
      const details = element('div', 'minutes-decision-details');
      if (decision.problem) details.append(rich(element('p', null, '问题 · '), decision.problem, `${path}/problem`));
      if (decision.options.length) details.append(element('p', null, '讨论方案'), listOf(decision.options, `${path}/options`));
      if (decision.basis) details.append(rich(element('p', null, '决策依据 · '), decision.basis, `${path}/basis`));
      if (details.hasChildNodes()) row.append(details);
      if (row.hasChildNodes()) rows.append(row);
    });
    region.append(rows);
    return region;
  }

  function actionSection(data, myIndexes, evidence) {
    const region = section('行动项', 'minutes-my-actions');
    const mineRows = element('ul', 'minutes-list minutes-action-list');
    const otherRows = element('ul', 'minutes-list minutes-action-list');
    data.actions.forEach((action, index) => {
      const myAction = myIndexes.has(index);
      const row = element('li', myAction ? 'minutes-action minutes-my-action' : 'minutes-action');
      row.id = `minutes-action-${index}`;
      const owner = element('span', 'minutes-action-owner');
      if (action.owner) {
        owner.append(evidenceRow(evidence, 'owner', index, action.owner, {
          claim: `${action.owner} · ${action.task}`, path: `actions/${index}/owner`
        }));
      } else {
        owner.textContent = '负责人待定';
      }
      const task = element('span', 'minutes-action-task');
      if (action.task) task.append(evidenceRow(evidence, 'action', index, action.task, { path: `actions/${index}/task` }));
      owner.prepend(minutesAvatar(action.owner, '负责人待定'));
      if (myAction) ($('.minutes-anchor-text', owner) || owner).append(element('span', 'minutes-owner-self', '（我）'));
      const due = element('span', 'minutes-action-due', action.due || '期限未定');
      due.classList.toggle('expired', Date.parse(state.deadlines?.[index]) <= Date.now());
      row.append(owner, task, due);
      (myAction ? mineRows : otherRows).append(row);
    });
    mineRows.append(...otherRows.children);
    region.append(mineRows.hasChildNodes() ? mineRows : element('p', 'minutes-secondary', '未记录行动项。'));
    return region;
  }

  function voiceChoices(candidate) {
    const choices = element('div', 'minutes-voice-choice');
    choices.dataset.voiceGroup = candidate.group;
    choices.dataset.lineId = candidate.lineId;
    choices.dataset.personId = candidate.personId;
    choices.append(element('span', 'minutes-voice-tag', `可能是 ${candidate.name}`));
    for (const [answer, label] of [['accept', '是他'], ['reject', '不是']]) {
      const button = element('button', 'btn text sm', label);
      button.type = 'button';
      button.dataset.voiceAction = answer;
      button.setAttribute('aria-label', `${label} · ${candidate.speaker}可能是 ${candidate.name}`);
      choices.append(button);
    }
    return choices;
  }

  function voiceCandidatesSection(candidates) {
    const region = section('待确认的发言人', 'minutes-voice-candidates');
    const list = element('ul', 'minutes-list');
    for (const candidate of candidates) {
      const row = element('li', 'minutes-voice-row');
      row.dataset.voiceGroup = candidate.group;
      const heading = element('div', 'minutes-voice-who');
      heading.append(element('span', 'minutes-speaker', candidate.speaker), voiceChoices(candidate));
      const evidence = element('div', 'minutes-voice-source');
      const jumpButton = element('button', 'btn text sm', candidate.time);
      jumpButton.type = 'button';
      jumpButton.dataset.voiceAction = 'jump';
      jumpButton.dataset.lineId = candidate.lineId;
      jumpButton.dataset.personId = candidate.personId;
      jumpButton.setAttribute('aria-label', `打开 ${candidate.time} 的原始转写`);
      evidence.append(jumpButton, element('p', 'minutes-secondary', candidate.text));
      row.append(heading, evidence);
      list.append(row);
    }
    region.append(list);
    return region;
  }

  function topicHeading(tag, title, time, path) {
    const heading = element(tag);
    if (Number.isFinite(time)) {
      const chip = element('button', 'minutes-timestamp minutes-topic-time num', clock(time));
      chip.setAttribute('aria-label', `从 ${clock(time)} 播放录音`);
      chip.onclick = () => { playbackTrigger = chip; player.hidden = false; void transport('timelinePlay', time); };
      heading.append(chip);
    }
    return rich(heading, title, path);
  }

  function discussion(topics, evidence, timestamps) {
    const region = section('讨论过程', 'minutes-discussion');
    let commitmentIndex = 0;
    topics.forEach((topic, topicIndex) => {
      const path = `topics/${topicIndex}`;
      const block = element('div', 'minutes-topic');
      const date = timestamps[topicIndex];
      if (topic.title) block.append(topicHeading('h3', topic.title, date?.time, `${path}/title`));
      topic.groups.forEach((group, groupIndex) => {
        const groupPath = `${path}/groups/${groupIndex}`;
        if (group.title) block.append(topicHeading('h4', group.title, date?.groups[groupIndex], `${groupPath}/title`));
        const list = element('ul');
        group.items.forEach((item, itemIndex) => {
          const row = element('li');
          const itemPath = `${groupPath}/items/${itemIndex}`;
          if (item.label === '承诺') {
            const index = commitmentIndex++;
            row.append(evidenceRow(evidence, 'commitment', index, item.text, { label: item.label, path: `${itemPath}/text` }));
          } else {
            if (item.label) row.append(rich(element('span', 'minutes-discussion-label'), item.label, `${itemPath}/label`));
            rich(row, item.text, `${itemPath}/text`);
          }
          list.append(row);
        });
        if (list.hasChildNodes()) block.append(list);
      });
      region.append(block);
    });
    if (!topics.length) region.append(element('p', 'minutes-secondary', '未记录可单列的讨论过程。'));
    return region;
  }

  function overview(board) {
    if (!(board.summary.length || board.cards.length || board.rows.length)) return null;
    const region = section(board.title || '会议概览', 'minutes-overview', 'board/title');
    const body = element('div', 'minutes-board');
    if (board.summary.length) body.append(listOf(board.summary, 'board/summary'));
    if (board.cards.length) {
      if (board.cardsTitle) body.append(rich(element('h3'), board.cardsTitle, 'board/cardsTitle'));
      const cards = element('div', 'minutes-board-cards');
      board.cards.forEach((card, index) => {
        const item = element('div', 'minutes-board-card');
        if (card.title) item.append(rich(element('h4'), card.title, `board/cards/${index}/title`));
        if (card.items.length) item.append(listOf(card.items, `board/cards/${index}/items`));
        cards.append(item);
      });
      body.append(cards);
    }
    if (board.rows.length) {
      if (board.tableTitle) body.append(rich(element('h3'), board.tableTitle, 'board/tableTitle'));
      const wrap = element('div', 'minutes-table-wrap');
      const table = element('table');
      const head = table.createTHead().insertRow();
      board.columns.forEach((title, index) => {
        const cell = rich(element('th'), title, `board/columns/${index}`);
        cell.scope = 'col';
        head.append(cell);
      });
      const rows = table.createTBody();
      board.rows.forEach((row, index) => {
        const line = rows.insertRow();
        row.forEach((value, column) => rich(line.insertCell(), value, `board/rows/${index}/${column}`));
      });
      wrap.append(table);
      body.append(wrap);
    }
    region.append(body);
    return region;
  }

  function excerpts(quotes, speakers) {
    const region = section('原话摘录', 'minutes-quotes');
    region.classList.add('minutes-collapsible');
    const toggle = element('button', 'minutes-collapse-toggle', `展开 ${quotes.length} 条原话`);
    toggle.type = 'button';
    toggle.setAttribute('aria-expanded', 'false');
    toggle.onclick = () => {
      const open = region.classList.toggle('open');
      toggle.setAttribute('aria-expanded', String(open));
      toggle.textContent = open ? '收起原话' : `展开 ${quotes.length} 条原话`;
    };
    region.append(toggle);
    const groups = new Map();
    quotes.forEach((quote, index) => {
      const key = visibleKey(quote.why);
      let group = groups.get(key);
      if (!group) {
        group = element('div', 'minutes-excerpt-group');
        if (key) group.append(rich(element('h3'), quote.why, `quotes/${index}/why`));
        groups.set(key, group);
        region.append(group);
      }
      const sample = element('blockquote', 'minutes-quotation');
      sample.append(element('p', null, quote.text));
      if (speakers[index]) sample.append(element('p', 'minutes-secondary minutes-speaker', speakers[index]));
      group.append(sample);
    });
    return region;
  }

  function appendDetails(doc, data, excerptSpeakers) {
    const board = overview(data.board);
    if (board) doc.append(board);
    if (data.flow) {
      const flow = section(data.flow.caption || '讨论流程', 'minutes-flow', 'flow/caption');
      const list = element('ol');
      data.flow.steps.forEach((step, index) => {
        const row = element('li');
        row.append(rich(element('h3'), step.title, `flow/steps/${index}/title`), listOf(step.items, `flow/steps/${index}/items`));
        list.append(row);
      });
      flow.append(list);
      if (data.flow.note) flow.append(rich(element('p', 'minutes-secondary'), data.flow.note, 'flow/note'));
      doc.append(flow);
    }
    // Chapters repeat the discussion topics; only show them when there are no topics to read.
    if (data.chapters.length && !data.topics.length) {
      const chapters = section('讨论过程', 'minutes-chapters');
      const list = element('ul');
      data.chapters.forEach((chapter, index) => {
        const row = element('li');
        const heading = element('h3');
        if (chapter.at) heading.append(element('span', 'minutes-timestamp num', chapter.at));
        rich(heading, chapter.title, `chapters/${index}/title`);
        row.append(heading, rich(element('p'), chapter.text, `chapters/${index}/text`));
        list.append(row);
      });
      chapters.append(list);
      doc.append(chapters);
    }
    if (data.quotes.length) doc.append(excerpts(data.quotes, excerptSpeakers));
  }

  function renderDocument(data, mine, evidenceIndexes, excerptSpeakers, timestamps, voiceCandidates) {
    const doc = document.createDocumentFragment();
    const evidence = evidenceIndexes
      ? Object.fromEntries(Object.entries(evidenceIndexes).map(([kind, indexes]) => [kind, new Set(indexes)]))
      : null;
    doc.append(decisions(data, evidence), actionSection(data, new Set(mine), evidence));
    if (voiceCandidates.length) doc.append(voiceCandidatesSection(voiceCandidates));
    doc.append(discussion(data.topics, evidence, timestamps));
    appendDetails(doc, data, excerptSpeakers);
    hideNameTooltip();
    reader.replaceChildren(doc);
    enterList(reader, '#minutes-decisions > ol > li, .minutes-action-list > li');
    for (const name of $$('.minutes-linked-name', reader)) {
      if (!name.closest('button')) name.tabIndex = 0;
    }
  }

  function renderFocus(items) {
    const list = $('#minutes-focus-items');
    const fragment = document.createDocumentFragment();
    items.forEach((item, index) => {
      const row = element('li');
      const label = [item.label, item.due].filter(Boolean).join(' · ');
      row.append(element('span', 'focus-label', label), document.createTextNode(item.text));
      if (item.canJump) {
        const button = element('button', 'btn text sm', '查看原文');
        button.dataset.action = 'focusJump';
        button.dataset.index = item.index ?? index;
        row.append(button);
      }
      fragment.append(row);
    });
    list.replaceChildren(fragment);
    $('#minutes-focus').hidden = items.length === 0;
  }

  function renderSidebar(data, mine, people) {
    const row = child => { const li = element('li'); li.append(child); return li; };
    const jumpLink = (target, text) => {
      const link = element('a', 'minutes-side-link', text);
      link.href = `#${target}`;
      link.dataset.jump = target;
      return link;
    };

    const tasks = mine.map(index => {
      const action = data.actions[index];
      const link = jumpLink(`minutes-action-${index}`, visibleKey(action.task));
      if (action.due) link.append(element('small', 'minutes-side-action-due', action.due));
      return row(link);
    });
    $('#minutes-side-actions').replaceChildren(...tasks);
    $('#minutes-side-outline').replaceChildren(...$$('.minutes-section', reader).map(section =>
      row(jumpLink(section.id, section.querySelector('h2').textContent))));
    const total = people.reduce((sum, person) => sum + person.speechMs, 0);
    const speakers = people.map((person, index) => {
      const button = element('button', 'minutes-side-link', person.name);
      button.type = 'button';
      button.dataset.action = 'participantJump';
      button.dataset.index = index;
      button.prepend(minutesAvatar(person.name));
      if (total && person.speechMs > 0) {
        const bar = Object.assign(element('meter'), { max: total, value: person.speechMs, ariaLabel: `${person.name}发言占比` });
        button.append(bar, element('small', 'num', Math.round(100 * person.speechMs / total) + '%'));
      }
      return row(button);
    });
    // Unidentified speakers fold into one summary row so named attendees stay readable.
    const isUnknown = name => unnamedAvatarText(name) != null;
    const named = speakers.filter((_, index) => !isUnknown(people[index].name));
    const unknown = speakers.filter((_, index) => isUnknown(people[index].name));
    const rows = [...named];
    if (unknown.length) {
      const share = total ? Math.round(100 * people.filter(p => isUnknown(p.name)).reduce((sum, p) => sum + p.speechMs, 0) / total) : 0;
      const toggle = element('button', 'minutes-side-link minutes-side-unknown', `另有 ${unknown.length} 位未识别`);
      toggle.type = 'button';
      toggle.prepend(minutesAvatar('', '未识别发言人'));
      if (share) toggle.append(element('small', 'num', share + '%'));
      toggle.setAttribute('aria-expanded', 'false');
      unknown.forEach(item => { item.hidden = true; });
      toggle.onclick = () => {
        const open = toggle.getAttribute('aria-expanded') !== 'true';
        toggle.setAttribute('aria-expanded', String(open));
        unknown.forEach(item => { item.hidden = !open; });
      };
      rows.push(row(toggle), ...unknown);
    }
    $('#minutes-side-people').replaceChildren(...rows);
  }

  function trackOutline() {
    if (sidebar.hidden || reader.hidden) return;
    const links = $$('#minutes-side-outline a');
    const boundary = page.getBoundingClientRect().top + page.clientHeight * .30;
    const current = links.filter(link => document.getElementById(link.dataset.jump)?.getBoundingClientRect().top <= boundary).at(-1) || links[0];
    const previous = $('#minutes-side-outline [aria-current]');
    if (!current || previous === current) return;
    previous?.removeAttribute('aria-current');
    current.setAttribute('aria-current', 'location');
    $('#minutes-side-outline').style.setProperty('--outline-y', current.parentElement.offsetTop + 'px');
  }

  function renderHistory(next) {
    const details = next.history;
    const opened = history.hidden && details;
    const wasFocused = history.contains(document.activeElement);
    history.hidden = !details;
    if (!details) {
      if (wasFocused) more.focus({ preventScroll: true });
      return;
    }
    const key = JSON.stringify(details.versions);
    if (key !== historyKey) {
      versions.replaceChildren(...details.versions.map(version => {
        const option = element('option', null, version.label);
        option.value = version.id;
        return option;
      }));
      historyKey = key;
    }
    versions.value = details.selectedId;
    const restore = $('#minutes-restore');
    restore.disabled = !details.canRestore;
    restore.title = details.restoreReason || '';
    if (opened) {
      history.scrollIntoView({ block: 'nearest' });
      versions.focus({ preventScroll: true });
    }
  }

  function hideUpdate() {
    clearTimeout(updateTimer);
    updated.hidden = true;
  }

  function showUpdate(update) {
    if (update.revision !== state?.revision) return;
    clearTimeout(updateTimer);
    updated.hidden = false;
    updateTimer = setTimeout(hideUpdate, 3000);
  }

  function showNameTooltip(name) {
    if (!name || tooltipTarget === name) return;
    hideNameTooltip();
    const row = name.closest('.minutes-action, .minutes-heading');
    const block = row || name.closest('h2, h3, h4, p, td, th, li') || name.closest('.minutes-anchor');
    if (!block) return;
    tooltipTarget = name;
    $('span', nameTooltip).textContent = name.dataset.hint || `原文写法：${name.dataset.original}`;
    if (row || block.matches('td, th, li')) block.append(nameTooltip);
    else block.after(nameTooltip);
    nameTooltip.hidden = false;
    name.setAttribute('aria-describedby', nameTooltip.id);
  }

  function hideNameTooltip() {
    tooltipTarget?.removeAttribute('aria-describedby');
    tooltipTarget = undefined;
    nameTooltip.hidden = true;
  }

  function renderStatus(next) {
    const status = next.status || (next.data ? 'ready' : 'empty');
    const panel = $('#minutes-state');
    const pip = $('#minutes-status-pip');
    pip.hidden = !next.writing && status !== 'failed';
    if (!pip.hidden) pip.src = next.writing ? 'pip/note-28.png' : 'pip/question-28.png';
    panel.dataset.status = status;
    panel.hidden = status === 'ready' && !next.detail;
    $('#minutes-state-title').textContent = next.statusText || stateLabels[status] || '会议纪要';
    writeOptional('#minutes-error-text', next.detail);
    const error = $('#minutes-error');
    if (error.hidden && next.detail) error.open = status === 'failed';
    error.hidden = !next.detail;

    const progress = $('#minutes-progress');
    progress.hidden = status !== 'generating';
    renderProgress(next);

    const coverage = next.coverage;
    writeOptional('#minutes-coverage', coverage);
    writeOptional('#minutes-archive-status', next.archiveStatus);
    writeOptional('#minutes-notice', next.notice);
    const filter = next.filter;
    $('#mic-filter').hidden = !filter;
    if (filter) {
      $('#mic-enabled').checked = filter.enabled;
      $('#mic-enabled').disabled = !!filter.lock || actionPending;
      $('#mic-fix').disabled = actionPending;
      $('#mic-status').textContent = [filter.status, filter.lock].filter(Boolean).join(' · ');
      writeOptional('#mic-fix', filter.action);
    }
    $('#minutes-notes').hidden = !(filter || coverage || next.archiveStatus || next.notice);
    $('#minutes-partial').hidden = !next.allowPartial;
  }

  function renderProgress(next) {
    writeOptional('#minutes-estimate', next.estimate);
    writeOptional('#minutes-state-description', next.description);
    const progress = $('#minutes-progress');
    if (Number.isFinite(next.progress)) progress.value = next.progress;
    else progress.removeAttribute('value');
  }

  function renderActions(actions, versionCount, deletionBlockReason) {
    for (const button of $$('.minutes-toolbar [data-action], .minutes-state-actions [data-action], .minutes-menu [data-action]')) {
      const action = button.dataset.action;
      const isExport = ['exportHtml', 'exportText', 'openHtml'].includes(action);
      button.hidden = !actions[isExport ? 'export' : action];
    }
    exportButton.hidden = !actions.export;
    const reason = $('#minutes-delete-reason');
    const deleteMeeting = $('[data-action="deleteMeeting"]');
    deleteMeeting.disabled = !!deletionBlockReason;
    deleteMeeting.title = deletionBlockReason || '';
    reason.textContent = deletionBlockReason || '';
    reason.hidden = !deletionBlockReason || !actions.deleteMeeting;
    $('#minutes-export-separator').hidden = !actions.export || !(actions.edit || actions.metadata || actions.history);
    $('#minutes-version-count').textContent = versionCount > 0 ? versionCount : '';
    more.hidden = menuItems(menu).length === 0;
    if (more.hidden || !exportMenu.hidden && !actions.export) closeMenu();
  }

  function renderSpeakerReview(review) {
    const key = JSON.stringify(review ?? null);
    if (key === speakerReviewKey) return;
    speakerReviewKey = key;
    const cards = [...(review?.cards || [])].sort((a, b) => b.lineCount - a.lineCount);
    const compact = cards.length >= 4;
    $('#minutes-speaker-review').hidden = cards.length === 0;
    $('#speaker-review-summary').hidden = !compact;
    $('#speaker-review-count').textContent = compact ? `${cards.length} 位未确认发言人（已按发言句数排序）` : '';
    const list = $('#speaker-review-list'), toggle = $('#speaker-review-toggle');
    list.replaceChildren();
    function showRows() {
      const count = compact && !speakerReviewExpanded ? 1 : cards.length;
      for (let index = list.children.length; index < count; index++) list.append(reviewRow(cards[index]));
      Array.from(list.children).forEach((row, index) => { row.hidden = index >= count; });
      toggle.setAttribute('aria-expanded', String(speakerReviewExpanded));
      toggle.textContent = speakerReviewExpanded ? '收起列表' : `展开全部 ${cards.length} 位`;
    }
    toggle.onclick = () => { speakerReviewExpanded = !speakerReviewExpanded; showRows(); };
    showRows();
    function reviewRow(card) {
      const row = element('li', 'speaker-review-row');
      const seconds = (card.endMs - card.startMs) / 1000;
      const audition = element('button', 'btn plain sm', `试听 ${Number(seconds.toFixed(1))} 秒`);
      audition.dataset.lineId = card.utteranceId;
      audition.dataset.previewLabel = audition.textContent;
      audition.setAttribute('aria-label', card.speaker + ' · ' + audition.textContent);
      audition.onclick = async () => {
        const stop = audition.getAttribute('aria-pressed') === 'true';
        if (!stop) { hidePlayer(); closeEvidence(false, false); }
        try { await bridge.call(stop ? 'speakerReviewStop' : 'speakerReviewPlay',
          { revision: state.revision, lineId: card.utteranceId }); }
        catch (error) { toast(error.message, null, 'error'); }
      };
      const picker = element('details', 'speaker-review-picker');
      const choose = element('summary', null, '确认整组 ' + card.lineCount + ' 句');
      choose.setAttribute('aria-label', '为' + card.speaker + '选择姓名');
      choose.title = '确认姓名后，可从试听区间保存声音样本并补认历史会议。';
      choose.setAttribute('aria-description', choose.title);
      const options = element('div', 'speaker-review-options');
      const createChoice = element('button', 'btn plain sm', '新建人物…');
      const create = element('form', 'speaker-review-create');
      create.hidden = true;
      const input = element('input');
      input.required = true;
      input.maxLength = 100;
      input.placeholder = '新人物姓名';
      input.setAttribute('aria-label', '新人物姓名');
      const save = element('button', 'btn primary sm', '新建并确认');
      create.append(input, save);
      const people = review.people.map(person => {
        const button = element('button', 'btn plain sm', person.name);
        button.dataset.personId = person.id;
        button.onclick = () => void confirm({ personId: person.id });
        return button;
      });
      options.append(...people, createChoice);
      picker.append(choose, options, create);
      async function confirm(identity) {
        if (speakerReviewSaving) return;
        speakerReviewSaving = true;
        const buttons = [save, createChoice, ...people];
        buttons.forEach(button => button.disabled = true);
        try {
          const result = await bridge.call('speakerReviewConfirm', { revision: state.revision, lineId: card.utteranceId, ...identity });
          if (!result?.assignedCount) { toast('认人卡已更新，请重新选择。'); return; }
          const message = result.sampleCount > 0 ? '已确认姓名并保存声音样本。' : '已确认姓名。';
          toast([message, result.voiceWarning].filter(Boolean).join(' '));
        } catch (error) {
          toast(error.message, null, 'error');
        } finally {
          speakerReviewSaving = false;
          buttons.forEach(button => button.disabled = false);
        }
      }
      createChoice.onclick = () => {
        create.hidden = !create.hidden;
        if (!create.hidden) input.focus();
      };
      create.onsubmit = event => {
        event.preventDefault();
        if (input.value.trim()) void confirm({ newName: input.value.trim() });
      };
      row.append(element('span', 'speaker-review-label', card.speaker), audition, picker);
      return row;
    }
  }

  function present(next) {
    const revisionChanged = state?.revision !== next.revision;
    if (next.meetingId && next.meetingId !== currentMeeting) {
      currentMeeting = next.meetingId;
      speakerReviewExpanded = false;
      speakerReviewKey = undefined;
      highlightedSpeaker = undefined;
      rhythmKey = undefined;
    }
    if (revisionChanged || next.status === 'loading' && state?.status !== 'loading') {
      hidePlayer();
      closeMenu();
      closeEvidence(false, false);
      hideUpdate();
      $('#minutes-allow-partial').checked = false;
    }
    state = next;
    page.dataset.wide = next.wide === true;
    document.body.dataset.minutesStatus = next.status || (next.data ? 'ready' : 'empty');
    document.body.dataset.minutesRevision = next.revision;
    const title = next.title || next.data?.title || '会议纪要';
    const linkedTitle = title === next.data?.title && next.nameLinks?.title;
    const nextHeadingKey = JSON.stringify([title, linkedTitle]);
    if (nextHeadingKey !== headingKey) {
      const heading = $('#minutes-title');
      heading.title = title;
      if (tooltipTarget && heading.contains(tooltipTarget)) hideNameTooltip();
      heading.replaceChildren();
      if (linkedTitle) {
        rich(heading, title, 'title');
        for (const name of $$('.minutes-linked-name', heading)) name.tabIndex = 0;
      } else heading.textContent = title;
      headingKey = nextHeadingKey;
    }
    const sourceLabel = $('#minutes-source-label');
    sourceLabel.textContent = next.sourceLabel || '';
    sourceLabel.hidden = !next.sourceLabel;
    const meta = $('#minutes-meta');
    const values = (next.meta || []).filter(Boolean);
    if (values.length === 0 && next.data) values.push(...[next.data.meta || next.data.date].filter(Boolean));
    meta.replaceChildren(...values.map(value => element('li', null, value)));
    const attendees = next.participants || [];
    if (attendees.length) {
      const faces = element('li', 'minutes-faces');
      faces.setAttribute('aria-label', attendees.map(person => person.name).join('、'));
      faces.append(...attendees.slice(0, 4).map(person => minutesAvatar(person.name)));
      if (attendees.length > 4) faces.append('+' + (attendees.length - 4));
      meta.append(faces);
    }
    meta.hidden = !meta.childElementCount;
    renderStatus(next);
    renderSpeakerReview(next.audioRetired ? null : next.speakerReview);
    renderRhythm(next.rhythm, !!next.audioRetired);
    renderActions(next.actions || {}, next.versionCount, next.deletionBlockReason);
    sidebar.hidden = next.wide !== true || !next.data;
    const marksPanel = $('#minutes-marks');
    const marksHost = sidebar.hidden ? $('.minutes-main') : sidebar;
    if (marksPanel.parentElement !== marksHost) marksHost.append(marksPanel);

    const key = next.data ? (next.documentKey || next.revision) : null;
    const mine = next.myActionIndexes || [];
    const evidenceIndexes = next.evidenceIndexes ?? null;
    const excerptSpeakers = next.excerptSpeakers || [];
    const people = next.participants || [];
    const timestamps = next.topicTimestamps || [];
    const voiceCandidates = next.voiceCandidates || [];
    const nextLayoutKey = JSON.stringify([mine, next.deadlines, next.marks, evidenceIndexes, excerptSpeakers, people, timestamps, next.nameLinks, voiceCandidates]);
    if (revisionChanged || key !== documentKey || nextLayoutKey !== layoutKey) {
      const changedDocument = key !== documentKey;
      const focused = !revisionChanged && !changedDocument && reader.contains(document.activeElement)
        ? document.activeElement.dataset : null;
      const selection = activeEvidence?.selection ?? (focused?.evidence
        ? { kind: focused.evidence, index: focused.index } : null);
      if (documentKey && changedDocument) {
        positions.set(documentKey, page.scrollTop);
        if (positions.size > 30) positions.delete(positions.keys().next().value);
      }
      if (next.data) {
        renderDocument(next.data, mine, evidenceIndexes, excerptSpeakers, timestamps, voiceCandidates);
        renderSidebar(next.data, mine, people);
      } else reader.replaceChildren();
      renderPipMarks(unmatchedMarks(next.marks || []));
      renderKeywords(next.keywords || [], next.keywordHits || []);
      let retired = $('#minutes-retired');
      if (!retired) { retired = element('p', 'minutes-retired'); retired.id = 'minutes-retired'; $('#minutes-notes').before(retired); }
      retired.textContent = next.audioRetired || '';
      retired.hidden = !next.audioRetired;
      document.body.classList.toggle('audio-retired', !!next.audioRetired);
      const agenda = next.agenda || [];
      $('#minutes-agenda').hidden = !agenda.length;
      $('#minutes-agenda-list').replaceChildren(...agenda.map(item => {
        const row = element('li', item.discussed ? 'yes' : 'no');
        row.append(element('b', null, item.discussed ? '已讨论' : '未提及'), element('span', null, item.text));
        return row;
      }));
      if (selection) {
        const { kind, index } = selection;
        const trigger = $(`[data-evidence="${kind}"][data-index="${index}"]`, reader);
        if (trigger && activeEvidence) {
          trigger.setAttribute('aria-expanded', 'true');
          activeEvidence.trigger = trigger;
        } else {
          trigger?.focus({ preventScroll: true });
        }
      }
      reader.hidden = !next.data;
      if (changedDocument) page.scrollTop = positions.get(key) || 0;
      documentKey = key;
      layoutKey = nextLayoutKey;
    }
    renderHistory(next);

    const focus = next.personalFocus || [];
    const focusKeyNext = JSON.stringify(focus);
    if (focusKeyNext !== focusKey) {
      renderFocus(focus);
      focusKey = focusKeyNext;
    }
    requestAnimationFrame(() => requestAnimationFrame(() => {
      if (state !== next || next.status === 'loading') return;
      trackOutline();
      document.body.dataset.paintedRevision = next.revision;
      document.body.dataset.paintedDocumentKey = key || '';
      if (!reportedRevisions.has(next.revision)) {
        reportedRevisions.add(next.revision);
        bridge.call('painted', { revision: next.revision }).catch(() => {});
      }
    }));
  }

  function unmatchedMarks(marks) {
    if (!marks.length) return [];
    const blocks = $$('#minutes-discussion li, #minutes-decisions .minutes-anchor-text, .minutes-action-task, .minutes-brief, .minutes-section p, .minutes-board li, #minutes-flow li li', reader);
    return marks.filter(mark => {
      if (!mark.quote) return true;
      for (const block of blocks) {
        const walk = document.createTreeWalker(block, NodeFilter.SHOW_TEXT);
        const parts = [];
        let text = '';
        for (let node; (node = walk.nextNode());) {
          if (!node.length) continue;
          const original = node.parentElement.closest('.minutes-linked-name')?.dataset.original || node.data;
          parts.push({ node, start: text.length, end: text.length + original.length });
          text += original;
        }
        const phrase = [mark.quote, ...(mark.facts || [])].find(value => value && text.includes(value));
        if (!phrase) continue;
        const start = text.indexOf(phrase), end = start + phrase.length;
        const first = parts.find(part => part.end > start), last = parts.find(part => part.end >= end);
        const existing = first.node.parentElement.closest('.minutes-inline-mark');
        if (existing?.contains(last.node)) {
          existing.dataset.hint = existing.dataset.hint.replace(' 记了一下', `、${mark.time} 记了一下`);
          existing.setAttribute('aria-label', existing.dataset.hint + '，查看原话');
          return false;
        }
        const range = new Range();
        range.setStart(first.node, Math.min(start - first.start, first.node.length));
        range.setEnd(last.node, end === last.end ? last.node.length : Math.min(end - last.start, last.node.length));
        const tag = element(first.node.parentElement.closest('button') ? 'mark' : 'button', 'minutes-inline-mark');
        tag.dataset.hint = `你在 ${mark.time} 记了一下`;
        tag.dataset.markOffset = mark.offset;
        tag.setAttribute('aria-label', tag.dataset.hint + '，查看原话');
        tag.append(range.extractContents());
        range.insertNode(tag);
        return false;
      }
      return true;
    });
  }

  function renderRhythm(r, retired) {
    const key = JSON.stringify([r, retired]);
    if (key === rhythmKey) return;
    rhythmKey = key;
    const box = $('#minutes-rhythm');
    box.hidden = !r;
    box.replaceChildren();
    if (!r) return;

    const durations = r.speakers.map(() => 0);
    for (const [who, start, end] of r.segments) durations[who] += end - start;
    const order = r.speakers.map((_, index) => index).sort((a, b) => durations[b] - durations[a]);
    // The golden-angle step gives adjacent speech-time ranks widely separated hues.
    const hues = [];
    order.forEach((who, rank) => { hues[who] = (216 + rank * 137.508) % 360; });
    if (!r.speakers.includes(highlightedSpeaker)) highlightedSpeaker = undefined;

    const strip = element('div', 'rhythm-strip');
    r.segments.forEach(([who, start, end]) => {
      const seg = element('button');
      seg.type = 'button';
      seg.dataset.speaker = who;
      seg.style.left = (100 * start / r.durationMs) + '%';
      seg.style.width = Math.max(.25, 100 * (end - start) / r.durationMs) + '%';
      seg.style.setProperty('--speaker-hue', hues[who]);
      seg.disabled = retired;
      seg.title = `${r.speakers[who]} · ${clock(start)}–${clock(end)}`;
      seg.setAttribute('aria-label', (retired ? '' : '试听 ') + seg.title);
      seg.onclick = () => { player.hidden = false; void transport('timelinePlay', start); };
      strip.append(seg);
    });
    const legend = element('div', 'rhythm-legend');
    let moreSpeakers;
    order.forEach((who, rank) => {
      const name = r.speakers[who];
      const item = element('button', null, name);
      item.type = 'button';
      item.dataset.speaker = who;
      item.style.setProperty('--speaker-hue', hues[who]);
      item.title = `突出显示${name}的发言片段`;
      item.setAttribute('aria-label', item.title);
      item.onclick = () => {
        highlightedSpeaker = highlightedSpeaker === name ? undefined : name;
        applyHighlight();
      };
      if (rank === 6) {
        moreSpeakers = element('details');
        moreSpeakers.append(element('summary', null, `其他 ${order.length - 6} 位发言人`));
        legend.append(moreSpeakers);
      }
      (moreSpeakers || legend).append(item);
    });
    function applyHighlight() {
      for (const segment of strip.children)
        segment.classList.toggle('dimmed', highlightedSpeaker != null && r.speakers[segment.dataset.speaker] !== highlightedSpeaker);
      for (const button of $$('button', legend))
        button.setAttribute('aria-pressed', String(r.speakers[button.dataset.speaker] === highlightedSpeaker));
    }
    applyHighlight();
    box.append(strip, legend);
  }

  // Watch words: matched against the finished transcript; each hit jumps to that second of audio.
  let keywordWords = [], keywordsOpen = false;
  function renderKeywords(words, hits) {
    keywordWords = words;
    const panel = $('#minutes-keywords');
    panel.hidden = !state || !state.data || (!words.length && !keywordsOpen);
    $('#minutes-kw-chips').replaceChildren(...words.map(word => {
      const chip = element('button', 'kw-chip', word);
      chip.type = 'button';
      chip.title = '移除关注词';
      chip.append(element('span', 'kw-x', '×'));
      chip.onclick = () => saveKeywords(keywordWords.filter(item => item !== word));
      return chip;
    }));
    const list = $('#minutes-kw-list');
    if (!words.length) { list.replaceChildren(element('li', 'minutes-secondary', '添加项目名、你的名字或“截止”等词，转写里出现时会列在这里。')); return; }
    if (!hits.length) { list.replaceChildren(element('li', 'minutes-secondary', '本场没有提到这些词。')); return; }
    list.replaceChildren(...hits.map(hit => {
      const row = element('li', 'minutes-mark');
      const time = element('button', 'minutes-timestamp num', hit.time);
      time.type = 'button';
      time.onclick = () => { player.hidden = false; void transport('timelinePlay', hit.offset); };
      const quote = element('p', 'selectable');
      const at = hit.quote.toLowerCase().indexOf(hit.word.toLowerCase());
      if (at >= 0) quote.append(hit.quote.slice(0, at), element('mark', 'kw-hit', hit.quote.slice(at, at + hit.word.length)), hit.quote.slice(at + hit.word.length));
      else quote.textContent = hit.quote;
      row.append(time, quote);
      return row;
    }));
  }
  function saveKeywords(words) {
    void bridge.call('setKeywords', { revision: state.revision, words }).catch(error => toast(error.message, null, 'error'));
  }
  document.addEventListener('click', event => {
    if (!event.target.closest('[data-local="keywords"]')) return;
    event.stopPropagation();
    keywordsOpen = true;
    $('#minutes-menu')?.setAttribute('hidden', '');
    $('#minutes-more')?.setAttribute('aria-expanded', 'false');
    $('#minutes-keywords').hidden = false;
    $('#minutes-kw-input').focus();
  }, true);
  $('#minutes-kw-form').onsubmit = event => {
    event.preventDefault();
    const input = $('#minutes-kw-input');
    const word = input.value.trim();
    if (word && !keywordWords.includes(word)) saveKeywords([...keywordWords, word]);
    input.value = '';
  };

  function renderPipMarks(marks) {
    const panel = $('#minutes-marks');
    panel.hidden = !marks.length;
    const list = $('#minutes-marks-list');
    const key = JSON.stringify(marks);
    if (list.dataset.key === key) return;
    list.dataset.key = key;
    list.replaceChildren(...marks.map(mark => {
      const row = element('li', 'minutes-mark');
      row.append(element('span', 'num', mark.time));
      row.append(element('p', 'selectable', mark.quote || '录音时留下的标记'));
      if (mark.canJump) {
        const jump = element('button', 'btn text sm', '查看原话');
        jump.type = 'button';
        jump.onclick = () => bridge.call('pipMark', { revision: state.revision, offset: mark.offset })
          .catch(error => toast(error.message, null, 'error'));
        row.append(jump);
      }
      return row;
    }));
  }

  function menuItems(popup) {
    return $$('button:not([hidden]):not([disabled])', popup);
  }

  function placeMenu(popup, x, y) {
    popup.style.left = `${Math.max(8, Math.min(x, innerWidth - popup.offsetWidth - 8))}px`;
    popup.style.top = `${Math.max(8, Math.min(y, innerHeight - popup.offsetHeight - 8))}px`;
  }

  function openMenu() {
    const anchor = more.getBoundingClientRect();
    menu.hidden = false;
    placeMenu(menu, anchor.right - menu.offsetWidth, anchor.bottom + 7);
    menu.classList.add('on');
    more.setAttribute('aria-expanded', 'true');
    menuItems(menu)[0]?.focus();
  }

  function openExport() {
    const parent = menu.getBoundingClientRect();
    const anchor = exportButton.getBoundingClientRect();
    exportMenu.hidden = false;
    const left = parent.left - exportMenu.offsetWidth - 7;
    placeMenu(exportMenu, left >= 8 ? left : parent.right + 7, anchor.top);
    exportMenu.classList.add('on');
    exportButton.setAttribute('aria-expanded', 'true');
    menuItems(exportMenu)[0]?.focus();
  }

  function closeExport(restoreFocus) {
    exportMenu.hidden = true;
    exportMenu.classList.remove('on');
    exportButton.setAttribute('aria-expanded', 'false');
    if (restoreFocus) exportButton.focus({ preventScroll: true });
  }

  function closeMenu(restoreFocus = false) {
    closeExport(false);
    if (menu.hidden) return;
    menu.hidden = true;
    menu.classList.remove('on');
    more.setAttribute('aria-expanded', 'false');
    if (restoreFocus) more.focus({ preventScroll: true });
  }

  async function runAction(button) {
    if (!state || actionPending) return;
    const action = button.dataset.action || 'previewVersion';
    const index = button.dataset.index;
    closeMenu(true);
    hideUpdate();
    actionPending = true;
    if (action === 'setFilter') button.disabled = $('#mic-fix').disabled = true;
    page.setAttribute('aria-busy', 'true');
    try {
      const args = { revision: state.revision, action, allowPartial: $('#minutes-allow-partial').checked };
      if (action === 'setFilter') args.enabled = button.checked;
      if (index !== undefined) args.index = Number(index);
      if (action === 'previewVersion') args.version = versions.value;
      const result = await bridge.call('action', args);
      if (result?.message) toast(result.message, null, result.tone);
    } catch (error) {
      toast(error.message, null, 'error');
    } finally {
      actionPending = false;
      if (state.filter) {
        $('#mic-enabled').disabled = !!state.filter.lock;
        $('#mic-enabled').checked = state.filter.enabled;
        $('#mic-fix').disabled = false;
      }
      page.removeAttribute('aria-busy');
    }
  }

  function fillLine(node, line) {
    node.hidden = !line;
    $('.minutes-voice-choice', node)?.remove();
    if (!line) return;
    $('.who', node).replaceChildren(
      element('span', 'minutes-speaker', line.speaker),
      element('span', 'ts num', line.time || '时间未标记')
    );
    const text = $('.txt', node);
    text.textContent = line.text;
    if (line.voiceCandidate) node.insertBefore(voiceChoices(line.voiceCandidate), text);
  }

  async function runVoiceAction(button) {
    if (!state || button.disabled) return;
    const choice = button.closest('.minutes-voice-choice') || button;
    const { lineId, personId, voiceGroup } = choice.dataset;
    const action = button.dataset.voiceAction;
    const args = { revision: state.revision, lineId, personId };
    if (action === 'jump') {
      button.disabled = true;
      try { await bridge.call('voiceJump', args); }
      catch (error) { toast(error.message, null, 'error'); }
      finally { button.disabled = false; }
      return;
    }
    const options = $$('button', choice);
    options.forEach(option => option.disabled = true);
    try {
      const result = await bridge.call('voiceResolve', { ...args, accept: action === 'accept' });
      if (state?.revision !== args.revision) return;
      if (!result?.resolved) {
        toast('发言人状态已更新，请重新查看。');
        return;
      }
      for (const node of $$('[data-voice-group]')) {
        if (node.dataset.voiceGroup === voiceGroup) node.remove();
      }
      const region = $('#minutes-voice-candidates');
      if (region && !$('.minutes-voice-row', region)) region.remove();
      toast(action === 'accept' ? '已确认发言人。' : '已排除此候选。');
    } catch (error) {
      toast(error.message, null, 'error');
    } finally {
      options.forEach(option => option.disabled = false);
    }
  }

  function evidenceStatus(status, message) {
    drawer.dataset.evidenceState = status;
    $('#minutes-evidence-lines').hidden = status !== 'found';
    writeOptional('#minutes-evidence-message', message);
  }

  async function openEvidence(trigger) {
    if (!state) return;
    hidePlayer();
    closeMenu();
    closeEvidence(false);
    hideNameTooltip();
    const { evidence: kind, index, text, claim } = trigger.dataset;
    const selection = { revision: state.revision, kind, index: Number(index), text };
    const request = { selection, trigger, canPlay: false, canJump: false };
    activeEvidence = request;
    trigger.setAttribute('aria-expanded', 'true');
    $('#minutes-claim-kind').textContent = evidenceLabels[kind];
    const claimText = $('#minutes-claim');
    claimText.replaceChildren();
    rich(claimText, claim || text);
    play.hidden = jump.hidden = true;
    evidenceStatus('loading', '正在查找原话…');
    updatePlayback({ state: 'stopped' });
    drawer.inert = false;
    drawer.setAttribute('aria-hidden', 'false');
    drawer.classList.add('on');
    scrim.classList.add('on');
    page.inert = true;
    $('#minutes-evidence-body').scrollTop = 0;
    closeButton.focus({ preventScroll: true });

    try {
      const result = await bridge.call('evidence', selection);
      if (activeEvidence !== request) return;
      if (!result?.text) {
        evidenceStatus('missing', '未找到原话');
        return;
      }
      request.canPlay = result.canPlay === true;
      request.canJump = result.canJump === true;
      fillLine($('#minutes-evidence-before'), result.before);
      fillLine($('#minutes-evidence-original'), result);
      fillLine($('#minutes-evidence-after'), result.after);
      drawer.dataset.lineId = result.lineId || '';
      play.hidden = !request.canPlay;
      jump.hidden = !request.canJump;
      evidenceStatus('found');
    } catch (error) {
      if (activeEvidence === request) evidenceStatus('failed', error.message || '原话读取失败');
    }
  }

  function closeEvidence(restoreFocus = true, report = true) {
    if (!activeEvidence) return;
    const { selection, trigger } = activeEvidence;
    activeEvidence = undefined;
    trigger.setAttribute('aria-expanded', 'false');
    page.inert = false;
    if (restoreFocus && trigger.isConnected) trigger.focus({ preventScroll: true });
    drawer.classList.remove('on');
    drawer.inert = true;
    drawer.setAttribute('aria-hidden', 'true');
    scrim.classList.remove('on');
    delete drawer.dataset.lineId;
    evidenceStatus('closed');
    updatePlayback({ state: 'stopped' });
    if (report) bridge.call('evidenceClose', selection).catch(() => {});
  }

  function updatePlayback(data) {
    drawer.dataset.playbackState = data.state;
    const playing = data.state === 'playing';
    $('use', play).setAttribute('href', playing ? '#i-stop' : '#i-play');
    $('span', play).textContent = playing ? '停止播放' : '播放这一句';
    play.disabled = data.state === 'opening';
    writeOptional('#minutes-playback-message', data.error || (play.disabled ? '正在打开录音…' : ''));
  }

  function clock(ms) {
    const seconds = Math.floor(ms / 1000);
    return [...(seconds >= 3600 ? [Math.floor(seconds / 3600)] : []), Math.floor(seconds / 60) % 60, seconds % 60]
      .map(value => String(value).padStart(2, '0')).join(':');
  }

  function hidePlayer() {
    clearTimeout(playbackTimer);
    playbackRequest++;
    player.hidden = true;
    paused = false;
  }

  async function transport(method, offset = 0) {
    clearTimeout(playbackTimer);
    const request = ++playbackRequest;
    try {
      const result = await bridge.call(method, { revision: state.revision, offset, rate });
      if (request !== playbackRequest || player.hidden) return;
      paused = method === 'timelineStop';
      if (result?.error) throw new Error(result.error);
      if (!paused && !result?.active) { hidePlayer(); return; }
      if (!paused) {
        seek.disabled = !result.end;
        seek.max = result.end || result.position;
        $('#player-end').textContent = result.end ? clock(result.end) : '时长未知';
      }
      if (!seek.matches(':active')) seek.value = paused ? result : result.position;
      $('#player-position').textContent = clock(seek.valueAsNumber);
      $('#player-toggle').textContent = paused ? '播放' : '暂停';
      if (!paused) playbackTimer = setTimeout(() => transport('timelineState'), 250);
    } catch (error) {
      if (request === playbackRequest) { hidePlayer(); toast(error.message, null, 'error'); }
    }
  }
  $('#player-toggle').onclick = () => transport(paused ? 'timelinePlay' : 'timelineStop', seek.valueAsNumber);
  $('#player-rate').onclick = event => {
    rate = rate === 2 ? 1 : rate + .5;
    event.currentTarget.textContent = `${rate}×`;
    bridge.call('timelineRate', { revision: state.revision, rate }).catch(error => toast(error.message, null, 'error'));
  };
  seek.oninput = () => { $('#player-position').textContent = clock(seek.valueAsNumber); };
  seek.onchange = () => { if (!paused) void transport('timelinePlay', seek.valueAsNumber); };
  $('#player-close').onclick = () => { void transport('timelineStop'); hidePlayer(); playbackTrigger?.focus({ preventScroll: true }); };

  async function playEvidence() {
    const request = activeEvidence;
    if (!request?.canPlay || play.disabled) return;
    const stop = drawer.dataset.playbackState === 'playing';
    if (!stop) updatePlayback({ state: 'opening' });
    try {
      await bridge.call(stop ? 'evidence-stop' : 'evidencePlay', request.selection);
    } catch (error) {
      if (activeEvidence === request) updatePlayback({ state: 'failed', error: error.message });
    }
  }

  async function jumpToEvidence() {
    const request = activeEvidence;
    if (!request?.canJump || jump.disabled) return;
    jump.disabled = true;
    try {
      await bridge.call('evidenceJump', request.selection);
      if (activeEvidence === request) closeEvidence();
    } catch (error) {
      toast(error.message, null, 'error');
    } finally {
      jump.disabled = false;
    }
  }

  document.addEventListener('click', event => {
    const mark = event.target.closest('[data-mark-offset]');
    if (mark) { bridge.call('pipMark', { revision: state.revision, offset: Number(mark.dataset.markOffset) }).catch(error => toast(error.message, null, 'error')); return; }
    const jumpLink = event.target.closest('[data-jump]');
    if (jumpLink) {
      event.preventDefault();
      const target = document.getElementById(jumpLink.dataset.jump);
      if (target) {
        target.tabIndex = -1;
        target.focus({ preventScroll: true });
        target.scrollIntoView({ block: 'start' });
      }
      return;
    }
    const button = event.target.closest('button');
    if (button?.dataset.evidence) void openEvidence(button);
    else if (button?.dataset.voiceAction) void runVoiceAction(button);
    else if (button?.dataset.action) void runAction(button);
  });
  versions.addEventListener('change', () => void runAction(versions));
  page.addEventListener('pointerover', event => showNameTooltip(event.target.closest('.minutes-linked-name, .minutes-inline-mark')));
  page.addEventListener('pointerout', event => {
    if (tooltipTarget?.contains(event.target) && !tooltipTarget.contains(event.relatedTarget)) hideNameTooltip();
  });
  page.addEventListener('focusin', event => {
    if (event.target.matches(':focus-visible'))
      showNameTooltip(event.target.closest('.minutes-linked-name, .minutes-inline-mark') || $('.minutes-linked-name, .minutes-inline-mark', event.target));
  });
  page.addEventListener('focusout', hideNameTooltip);
  more.addEventListener('click', () => menu.hidden ? openMenu() : closeMenu(true));
  exportButton.addEventListener('click', () => exportMenu.hidden ? openExport() : closeExport(true));
  closeButton.addEventListener('click', () => closeEvidence());
  scrim.addEventListener('click', () => closeEvidence());
  play.addEventListener('click', playEvidence);
  jump.addEventListener('click', jumpToEvidence);
  page.addEventListener('scroll', () => { if (!menu.hidden) closeMenu(); hideNameTooltip(); trackOutline(); }, { passive: true });
  window.addEventListener('resize', () => { closeMenu(); hideNameTooltip(); });
  document.addEventListener('pointerdown', event => {
    if (!menu.hidden && ![menu, exportMenu, more].some(node => node.contains(event.target))) closeMenu();
  });

  document.addEventListener('keydown', event => {
    if (event.key === 'Escape') {
      if (activeEvidence) closeEvidence();
      else if (!exportMenu.hidden) closeExport(true);
      else if (!menu.hidden) closeMenu(true);
      else if (!nameTooltip.hidden) hideNameTooltip();
      else return;
      event.preventDefault();
      return;
    }
    if (activeEvidence && event.key === 'Tab') {
      const buttons = $$('button', drawer).filter(button => !button.disabled && button.getClientRects().length > 0);
      const end = event.shiftKey ? buttons[0] : buttons.at(-1);
      if (document.activeElement === end || !drawer.contains(document.activeElement)) {
        (event.shiftKey ? buttons.at(-1) : buttons[0])?.focus();
        event.preventDefault();
      }
      return;
    }
    if (menu.hidden) return;
    const popup = exportMenu.hidden ? menu : exportMenu;
    const items = menuItems(popup);
    const current = items.indexOf(document.activeElement);
    const next = {
      ArrowDown: (current + 1) % items.length,
      ArrowUp: (current + items.length - 1) % items.length,
      Home: 0,
      End: items.length - 1
    }[event.key];
    if (Number.isInteger(next)) items[next]?.focus();
    else if (event.key === 'ArrowRight' && exportMenu.hidden && document.activeElement === exportButton) openExport();
    else if (event.key === 'ArrowLeft' && !exportMenu.hidden) closeExport(true);
    else if (event.key === 'Tab') closeMenu(true);
    else return;
    if (event.key !== 'Tab') event.preventDefault();
  });

  bridge.on('minutes', present);
  bridge.on('minutes-progress', next => {
    if (state?.revision === next.revision && state.status === 'generating') renderProgress(next);
  });
  $('#mic-enabled').onchange = event => void runAction(event.target);
  bridge.on('minutes-reset', () => { hidePlayer(); closeMenu(); closeEvidence(false, false); hideUpdate(); hideNameTooltip(); });
  bridge.on('minutes-updated', showUpdate);
  bridge.on('minutes-focus-failure', () => {
    const failure = $('#minutes-state[data-status="failed"]');
    if (failure) {
      failure.scrollIntoView({ block: 'start' });
      failure.focus({ preventScroll: true });
    }
  });
  bridge.on('minutes-playback', data => { if (activeEvidence?.canPlay) updatePlayback(data); });
  bridge.on('speaker-review', data => {
    if (data.revision === state?.revision && !state.audioRetired) renderSpeakerReview(data.review);
  });
  bridge.on('speaker-review-playback', data => {
    const audition = $$('#speaker-review-list button[data-line-id]').find(button => button.dataset.lineId === data.lineId);
    if (!audition) return;
    const active = data.state === 'opening' || data.state === 'playing';
    audition.setAttribute('aria-pressed', String(active));
    audition.textContent = active ? '停止试听' : audition.dataset.previewLabel;
    if (data.error) toast(data.error, null, 'error');
  });
  bridge.on('toast', data => toast(data.text, null, data.tone));
  if (bridge.available) void bridge.ready();
})();
