(() => {
  const page = $('#weeklyReview'), content = $('#weekContent');
  let revision = 0, current = null, sources = [];
  const dayLabel = iso => `${Number(iso.slice(5, 7))}月${Number(iso.slice(8, 10))}日`;
  const sourceLinks = rows => rows.map(source => {
    const index = sources.push(source) - 1;
    return `<button type="button" class="btn text sm" data-week-source="${index}" title="${esc(source.quote || source.meetingTitle)}">${esc(source.meetingTitle)}</button>`;
  }).join('');
  const section = (title, facts) =>
    `<section class="card week-section"><h2>${title}</h2>${facts.length ? '<ul>' + facts.map(item =>
      `<li><strong>${esc(item.text)}</strong><div class="week-sources">${sourceLinks(item.sources)}</div></li>`).join('') + '</ul>' : ''}</section>`;

  // A light, optional observation about the user's own filler words; hidden after "不再显示".
  const catchphrases = items => {
    let off = false;
    try { off = localStorage.getItem('unmute.catchphrases') === 'off'; } catch { }
    if (off || !items.length) return '';
    const top = items[0];
    return `<section class="card week-section week-quirk"><h2>本周口头禅</h2><p>这周你说了 <b class="num">${top.count}</b> 次「${esc(top.word)}」${items.length > 1 ? `，其次是${items.slice(1).map(i => `「${esc(i.word)}」`).join('、')}` : ''}。</p>
      <button type="button" class="btn text sm" data-quirk-off>不再显示</button></section>`;
  };

  async function open(week = null) {
    const token = ++revision;
    $('#page').hidden = true;
    page.hidden = false;
    $('#weekDates').textContent = '';
    $('#previousWeek').disabled = $('#nextWeek').disabled = true;
    content.innerHTML = '<p class="card">正在汇总本周资料…</p>';
    try {
      const result = await bridge.call('weekly-review', week);
      if (token !== revision) return;
      current = result;
      sources = [];
      $('#weekHeading').textContent = result.current ? '本周回看' : '每周回看';
      $('#weekDates').textContent = `${result.start.slice(0, 4)} 年 ${dayLabel(result.start)}至${dayLabel(result.end)}`;
      $('#previousWeek').disabled = false;
      $('#copyWeek').disabled = false;
      $('#nextWeek').disabled = result.current;
      content.innerHTML = `<section class="card week-counts" aria-label="本周概况">
        <span><b class="num">${result.meetingCount}</b> 场会议</span>
        <span><b class="num">${result.completedCount}</b> 项完成</span>
        <span><b class="num">${result.newCount}</b> 项新增</span></section>`
        + section('主要主题', result.topics)
        + section('卡住的事', result.blocked)
        + section('常见参会人', result.frequentPeople)
        + catchphrases(result.catchphrases || []);
      page.scrollTop = 0;
    } catch (error) {
      if (token === revision) content.innerHTML = `<p class="card">${esc(error.message)}</p>`;
    }
  }

  function shift(days) {
    if (!current) return;
    const date = new Date(current.start + 'T00:00:00Z');
    date.setUTCDate(date.getUTCDate() + days);
    void open(date.toISOString().slice(0, 10));
  }
  $('#openWeek').onclick = () => void open();
  function closeOverviewReview(focus) {
    ++revision;
    page.hidden = true;
    $('#yearScrim').hidden = true;
    $('#page').hidden = false;
    if (focus) $('#openWeek').focus();
  }
  $('#closeWeek').onclick = () => closeOverviewReview(true);
  bridge.on('daily-open', () => closeOverviewReview(false));
  $('#copyWeek').onclick = async () => {
    if (!current) return;
    const r = current, list = items => items.map(item => `- ${item.text}`).join('\n');
    const text = [`本周（${dayLabel(r.start)}–${dayLabel(r.end)}）`,
      `参加会议 ${r.meetingCount} 场，完成 ${r.completedCount} 项，新增 ${r.newCount} 项。`,
      r.topics.length ? `主要工作：
${list(r.topics)}` : '',
      r.blocked.length ? `待推进：
${list(r.blocked)}` : ''].filter(Boolean).join('\n\n');
    try { await navigator.clipboard.writeText(text); toast('已复制，可粘贴到周报里修改'); }
    catch { toast('复制失败，请重试'); }
  };
  $('#previousWeek').onclick = () => shift(-7);
  $('#nextWeek').onclick = () => shift(7);
  content.addEventListener('click', event => {
    if (!event.target.closest('[data-quirk-off]')) return;
    try { localStorage.setItem('unmute.catchphrases', 'off'); } catch { }
    event.target.closest('.week-quirk')?.remove();
  });
  content.onclick = event => {
    const target = event.target.closest('[data-week-source]');
    if (target && sources[Number(target.dataset.weekSource)])
      void bridge.call('weekly-source', sources[Number(target.dataset.weekSource)]).catch(error => toast(error.message, null, 'error'));
  };
  bridge.on('weekly-open', week => void open(week));

  // Year in review: a few slidable cards, computed locally; screenshot-friendly.
  let yearSlides = [], yearIndex = 0;
  const showYear = () => {
    $('#yearSlide').innerHTML = yearSlides[yearIndex];
    $('#yearSlide').classList.remove('in'); void $('#yearSlide').offsetWidth; $('#yearSlide').classList.add('in');
    $('#yearDots').innerHTML = yearSlides.map((_, i) => `<i class="${i === yearIndex ? 'on' : ''}"></i>`).join('');
    $('#yearPrev').disabled = yearIndex === 0;
    $('#yearNext').textContent = yearIndex === yearSlides.length - 1 ? '完成' : '下一张';
  };
  $('#openYear').onclick = async () => {
    $('#yearScrim').hidden = false;
    $('#yearSlide').innerHTML = '<p class="year-sub">正在整理这一年的会议…</p>';
    try {
      const y = await bridge.call('annual-review');
      const big = (n, unit) => `<b class="year-num num">${n}</b><span class="year-unit">${unit}</span>`;
      yearSlides = [
        `<p class="year-kicker">${y.year} 年</p><h2>你的会议年度回顾</h2><img src="AppIconBig.png" width="96" height="96" alt="">`,
        `<p class="year-kicker">这一年</p><div>${big(y.meetingCount, '场会议')}</div><p class="year-sub">共 ${y.hours} 小时${y.first ? `，从 ${esc(y.first.date)} 的「${esc(y.first.title)}」开始` : ''}</p>`,
        y.longest ? `<p class="year-kicker">最长的一场</p><h2>${esc(y.longest.title)}</h2><div>${big(y.longest.minutes, '分钟')}</div>` : '',
        y.busiestMonth ? `<p class="year-kicker">最忙的月份</p><div>${big(y.busiestMonth, '月')}</div><p class="year-sub">这个月开了 ${y.busiestCount} 场会</p>` : '',
        `<p class="year-kicker">说到做到</p><div>${big(y.completed, '件')}</div><p class="year-sub">今年完成的跟进</p>`,
        y.catchphrase ? `<p class="year-kicker">年度口头禅</p><h2>「${esc(y.catchphrase.word)}」</h2><p class="year-sub">这一年说了 ${y.catchphrase.count} 次</p>` : '',
      ].filter(Boolean);
      yearIndex = 0; showYear();
    } catch (error) { $('#yearSlide').innerHTML = `<p class="year-sub">${esc(error.message)}</p>`; }
  };
  $('#yearPrev').onclick = () => { if (yearIndex > 0) { yearIndex--; showYear(); } };
  $('#yearNext').onclick = () => { if (yearIndex < yearSlides.length - 1) { yearIndex++; showYear(); } else $('#yearScrim').hidden = true; };
  $('#yearClose').onclick = () => { $('#yearScrim').hidden = true; };
})();
