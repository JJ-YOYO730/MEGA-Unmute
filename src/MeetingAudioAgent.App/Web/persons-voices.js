'use strict';

// 声音整理: recurring unnamed voices across meetings, and "可能是某某" suggestions to confirm in bulk.
(() => {
  const dialog = $('#voiceTidyDialog');
  const body = $('#voiceTidyBody');
  const entry = $('#voiceTidyOpen');
  let tidy = null;
  let working = false;

  const meetingLine = item => `<li><button type="button" class="btn text sm" data-tidy-open data-recording="${esc(item.recording)}" data-line="${esc(item.line)}">${esc(item.meeting)}</button>
    <span class="muted">${esc((item.text || '').slice(0, 60))}</span></li>`;

  function render() {
    if (!tidy) { body.innerHTML = loadingList('正在比对各场会议的声音…'); return; }
    const total = tidy.groups.length + tidy.advice.reduce((sum, group) => sum + group.items.length, 0);
    $('#voiceTidyCount').textContent = total ? String(total) : '';
    const options = tidy.persons.map(person => `<option value="${esc(person.id)}">${esc(person.name)}</option>`).join('');
    const groups = tidy.groups.map(group => `<section class="tidy-card" data-group="${esc(group.key)}">
        <h3>出现在 ${group.meetings} 场会议 · 共约 ${group.minutes} 分钟</h3>
        <ul class="tidy-lines">${group.appearances.map(meetingLine).join('')}</ul>
        ${readOnly ? '' : `<div class="people-actions">
          <select aria-label="这个声音是谁"><option value="">新建人物…</option>${options}</select>
          <button type="button" class="btn primary sm" data-tidy-name>命名全部</button>
          <button type="button" class="btn text sm" data-tidy-ignore>不是同一个人</button></div>`}
      </section>`).join('');
    const advice = tidy.advice.map(group => `<section class="tidy-card" data-person="${esc(group.person)}">
        <div class="person-group-head"><h3>可能是 ${esc(group.name)} · ${group.items.length} 段</h3>
          ${readOnly ? '' : '<button type="button" class="btn tint sm" data-tidy-all>全部确认</button>'}</div>
        <ul class="tidy-lines">${group.items.map(item => `<li data-line="${esc(item.line)}">
          <button type="button" class="btn text sm" data-tidy-open data-recording="${esc(item.recording)}" data-line="${esc(item.line)}">${esc(item.meeting)}</button>
          <span class="muted">${esc((item.text || '').slice(0, 60))}</span>
          ${readOnly ? '' : `<span class="tidy-answer"><button type="button" class="btn text sm" data-tidy-answer="yes" aria-label="是${esc(group.name)}">是</button>
          <button type="button" class="btn text sm" data-tidy-answer="no" aria-label="不是${esc(group.name)}">不是</button></span>`}</li>`).join('')}</ul>
      </section>`).join('');
    body.innerHTML = `<h3 class="tidy-heading">常出现的陌生声音</h3>
      <p class="muted">这些声音在好几场会议里都没有名字，听起来是同一个人。起一次名，所有会议一起补上，并记住这个声音。</p>
      ${groups || '<p class="muted">暂时没有。</p>'}
      <h3 class="tidy-heading">可能是谁</h3>
      <p class="muted">声音像某人，但把握不够，没有自动填名字。点会议名可打开原句试听。</p>
      ${advice || '<p class="muted">暂时没有需要确认的发言。</p>'}`;
  }

  async function refresh() {
    let result;
    try { result = await bridge.call('voice-tidy', {}); }
    catch (error) { body.textContent = error.message; return; }
    if (result) { tidy = result; render(); }
  }

  async function act(method, args) {
    if (working) return;
    working = true;
    body.setAttribute('aria-busy', 'true');
    try {
      const result = await bridge.call(method, args);
      if (result?.tidy) { tidy = result.tidy; render(); }
      if (result?.message) toast(result.message);
    } catch (error) { toast(error.message, null, 'error'); }
    finally { working = false; body.removeAttribute('aria-busy'); }
  }

  entry.onclick = () => { render(); dialog.showModal(); void refresh(); };
  $('#voiceTidyClose').onclick = () => dialog.close();
  body.addEventListener('click', event => {
    const open = event.target.closest('[data-tidy-open]');
    if (open) {
      dialog.close();
      void bridge.call('voice-tidy-open', { recording: open.dataset.recording, line: open.dataset.line });
      return;
    }
    const card = event.target.closest('.tidy-card');
    if (!card) return;
    if (event.target.closest('[data-tidy-name]')) void act('voice-tidy-name', { group: card.dataset.group, person: $('select', card).value });
    else if (event.target.closest('[data-tidy-ignore]')) void act('voice-tidy-ignore', { group: card.dataset.group });
    else if (event.target.closest('[data-tidy-all]')) void act('voice-tidy-advice-all', { person: card.dataset.person });
    else if (event.target.closest('[data-tidy-answer]')) {
      const line = event.target.closest('li').dataset.line;
      void act('voice-tidy-advice', { person: card.dataset.person, line, answer: event.target.closest('[data-tidy-answer]').dataset.tidyAnswer });
    }
  });

  // Count once the page has settled so the entry shows how much is waiting.
  setTimeout(refresh, 1500);
})();
