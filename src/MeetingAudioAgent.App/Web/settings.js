(() => {
  const text = (id, label, options = '') =>
    `<div class="settings-field${/（(秒|HH:mm|\d)/.test(label) ? ' short' : ''}"><label for="${id}">${label}</label><input id="${id}" autocomplete="off" ${options}></div>`;
  const toggle = (name, label, capture = false, hint = '') =>
    `<label class="settings-toggle"${hint ? ` title="${hint}"` : ''}><input type="checkbox" role="switch" ${capture ? 'data-capture' : 'id'}="${name}"${hint ? ` aria-description="${hint}"` : ''}><span>${label}</span></label>`;
  const button = (action, label, style = 'plain', hint = '') =>
    `<button type="button" class="btn ${style}" data-action="${action}"${hint ? ` title="${hint}"` : ''} disabled>${label}</button>`;
  const card = (title, contents) => `<section class="card"><h2>${title}</h2>${contents}</section>`;
  const pair = (left, right) => `<div class="settings-pair">${left}${right}</div>`;
  const advanced = (contents, label = '高级') => `<details class="card"><summary>${label}</summary><div class="advanced">${contents}</div></details>`;
  const status = id => `<p id="${id}" role="status"></p>`;
  const tools = (field, action, label, more = '') => `<div class="field-tools">${field}${button(action, label)}${more}</div>`;
  const model = (id, label, action) => `<div class="settings-field">
    <label for="${id}">${label}</label>
    <div class="model-entry"><input id="${id}" autocomplete="off" spellcheck="false" aria-describedby="${id}Status">
      ${button(action, '获取模型列表')}</div>
    <p id="${id}Status" class="model-status" role="status"></p>
    <label class="model-options" hidden>已获取的模型
      <select id="${id}Options" data-model-for="${id}" disabled></select>
    </label></div>`;
  const buttons = (...items) => `<div class="settings-buttons">${items.join('')}</div>`;
  const service = (title, action, contents) => `<section class="card service-card">
    <div class="service-head"><h3>${title}</h3>${button(action, '测试连接')}</div>
    <p class="connection-status" id="${action}-status" role="status"></p>${contents}</section>`;
  const inputFolders = '<div class="settings-field" id="folderGroup" tabindex="-1" role="group" aria-labelledby="folderTitle">' +
    '<div class="service-head"><h3 id="folderTitle">录音文件夹</h3>' + button('input-folder', '添加文件夹') + '</div>' +
    '<ul id="folderList"></ul><p id="folderEmpty">尚未添加录音文件夹。</p><input id="InputDirectories" type="hidden"></div>';
  const groups = [
    ['recording', '录音', card('录音与导出位置',
      inputFolders +
      tools(text('OutputDirectory', '会议归档文件夹', 'spellcheck="false" title="新录音、原始转写稿和 HTML 纪要按周、日期、会议归档。"'), 'output-folder', '选择…', button('open-archive', '打开归档')) +
      '<p class="muted">按周 → 日期 → 会议保存录音、转写稿和 HTML 纪要。更改位置后，已有的内置录音保留在原位置。</p>' +
      toggle('ArchiveImportedAudio', '保留导入录音的归档副本', false, '归档转写稿时复制一份原音，外部源文件保留在原处。关闭后不再新增副本。')) +
      '<section class="capture-settings"><h2 title="更改立即生效并保存。">录音设备</h2>' +
      toggle('autoRecordMeetings', '自动录制会议', true) +
      '<label class="settings-field">麦克风<select data-capture="microphoneDeviceId" aria-label="录音麦克风"></select></label>' +
      toggle('rememberMicrophoneDevice', '记住所选麦克风', true) +
      toggle('followMeetingMicrophoneMute', '跟随会议客户端静音', true) +
      toggle('meetingPageSpeakerLabelsEnabled', '自动标注发言人（钉钉、企业微信、飞书）', true, '录音时在本机读取会议窗口的发言提示。人工确认和明确匹配的本地声纹优先。关闭后停止读取并隐藏会议页面标注。') +
      toggle('learnVoiceFromMeetingPage', '用会议标注学习声纹', true, '需要开启自动标注。每场至少两段独立清晰发言，每段至少 3 秒。跨场验证与补样必须直接读到姓名。') +
      toggle('writeMeetingPageVoices', '允许写入人物档案和声纹库', true, '核对模拟结果后再开启。仅对之后的学习生效，首次只建候选，另一场验证通过后启用。') +
      '<p class="muted" role="status" id="learningMode"></p>' +
      toggle('muted', '关闭当前录音的麦克风', true) +
      '<div class="settings-buttons"><button class="btn text" data-capture-action="status">录音状态与恢复…</button></div><p id="captureUnavailable" hidden>当前录音不可用</p></section>' +
      card('录音过滤', pair(text('RecordingMinimumSeconds', '最短录音（秒）', 'inputmode="decimal" title="填写 0 可关闭录音时长过滤。"'),
        text('RecordingSpeechMinimumSeconds', '最短有效人声（秒）', 'inputmode="decimal" title="填写 0 可关闭人声时长过滤。"')) +
        '<p class="muted">未达到任一门槛的新录音会集中存入归档根目录下的「已过滤」文件夹。可在录音列表中恢复。过滤满 7 天后，原音会移到回收站。</p>') +
      advanced(toggle('Recursive', '扫描子目录', false, '「文档」、用户主文件夹和磁盘根目录默认只扫描当前层。可在导入时选择扫描子目录。') +
        text('Extensions', '音频后缀（逗号分隔）') +
        '<div class="settings-field"><label for="CompletionPolicy">录音完成策略</label><select id="CompletionPolicy"><option value="0">文件稳定</option><option value="1">完成标记</option></select></div>' +
        pair(text('StableSeconds', '稳定等待（秒）'), text('MarkerSuffix', '完成标记后缀')) +
        toggle('KeepOnlySelf', '新录音默认启用「麦克风仅保留本人」', false, '适用于已确认声道来源的录音。可在「人物 → 我」核对声纹。'))],
    ['speech', '转写', service('语音转写服务', 'test-speech', text('ApiBaseUrl', '服务地址（HTTPS）', 'spellcheck="false" title="变更服务地址或工作空间后需重新填写语音密钥。"') +
      model('AsrModel', '转写模型', 'list-speech-models') +
      text('ApiKey', 'API 密钥', 'type="password"') +
      buttons(button('clear-asr-key', '清除转写密钥', 'text')) +
      toggle('AutoProcess', '自动转写新录音', false, '会议自动录音单独控制。关闭后，已在队列中的录音仍会继续处理。')) +
      card('用量明细', buttons(button('speech-usage', '每次转写的 Token 用量…'), button('hotwords', '热词管理…'))) +
      advanced(text('Workspace', '工作空间（可留空）') +
        pair(text('Concurrency', '转写在途请求（1–16）'), text('TimeoutSeconds', '请求超时（秒）')) +
        text('RateRetries', '限流重试（0–3）'))],
    ['minutes', '纪要', service('文字服务', 'test',
      '<div id="textPausePanel" hidden><p id="textPauseStatus" role="status"></p>' +
      button('resume-text', '恢复文字请求') + '</div>' +
      text('TextApiBaseUrl', '服务地址（HTTPS）', 'spellcheck="false" title="更改服务地址后需重新填写密钥。"') +
      model('TextApiModel', '模型名称', 'list-text-models') +
      '<div class="settings-field"><label for="TextBackupModel">备用模型（可选，同一服务）</label>' +
      '<div class="model-entry"><input id="TextBackupModel" autocomplete="off" spellcheck="false" aria-describedby="backupHint">' +
      button('use-backup', '使用备用模型') + '</div>' +
      '<p class="muted" id="backupHint">手动交换主、备用模型，保存后用于新任务。不会自动重发。</p></div>' +
      text('TextApiKey', 'API 密钥', 'type="password"') +
      buttons(button('clear-text-key', '清除纪要密钥', 'text')) +
      toggle('AutoGenerateMinutes', '自动为新录音整理和归档纪要', false, '只处理新完成的转写。任务分类无法在本地修正时，自动重试一次，可能额外计费。额度用尽后可在全部录音中选择重试失败纪要。')) +
      card('纪要整理',
        toggle('EnableLongMeetingSplit', '超出容量时允许分段整理') +
        '<p class="muted">最多分 6 段，另做 1 次合并，可能额外计费。普通会议仍整场生成。</p>' +
        '<div class="settings-field"><label for="MinutesGlossary">纪要术语表（可选）</label>' +
        '<textarea id="MinutesGlossary" aria-describedby="glossaryHint" spellcheck="false" rows="4" placeholder="ECU=电控单元,电子控制单元&#10;[6102] PAB=派诶比,帕比&#10;FTTI"></textarea>' +
        '<p class="muted" id="glossaryHint">每行一条，最多 60 行。等号后填写别名。用 [项目名] 限定时，需同场匹配项目和术语。仅将匹配的词条提示给文字服务，保留原始转写。</p></div>') +
      card('用量明细', buttons(button('text-usage', '按会议、日期查看用量和费用…'))) +
      advanced(pair(text('TextConcurrency', '文字整理初始并发（1–16）', 'title="初始并发默认 8 路。设置 8 路或以上时，程序按耗时和限流情况调整。"'), text('MeetingsTimeZone', '会议时区')) +
        pair(text('TextTimeout', '请求超时（秒）'), text('TextRetries', '限流重试（0–5）')) +
        pair(text('TextInputLimit', '单次输入字符上限'), text('TextOutputLimit', '输出 Token 上限')) +
        text('TextReasoningEffort', '模型思考强度（留空跟随服务）', 'list="reasoning"') +
        '<datalist id="reasoning"><option value="low"><option value="medium"><option value="high"></datalist>' +
        toggle('TextUseMaxCompletion', '兼容 max_completion_tokens'))],
    ['calendar', '日历同步', calendarSettingsContent()],
    ['assistant', '个人助理', card('提醒',
      toggle('CompanionWeekdaysOnly', '仅工作日') +
      toggle('CompanionAfterMeetingEnabled', '会后小结') + text('CompanionAfterMeetingLimit', '小结每日上限（1–10）') +
      toggle('CompanionQuestionEnabled', '不确定就问') + text('CompanionQuestionLimit', '提问每日上限（1–3）') +
      toggle('CompanionWrapUpEnabled', '下班收尾') + text('CompanionWrapUpTime', '收尾时间（HH:mm）')) +
      card('每周回看', toggle('CompanionWeeklyPraiseEnabled', '收尾时显示本周完成情况') +
        toggle('CompanionWeeklyReviewEnabled', '提醒每周回看') +
        text('CompanionWeeklyReviewTime', '最后一个工作日的提醒时间（HH:mm）')) +
      card('勿扰时段', toggle('CompanionQuietEnabled', '启用勿扰') +
        pair(text('CompanionQuietStart', '开始（HH:mm）'), text('CompanionQuietEnd', '结束（HH:mm）'))) +
      card('悬浮 Pip', toggle('CompanionFloatingPipEnabled', '显示桌面悬浮 Pip', false, '共享整个桌面时可见。可用 Ctrl+K 开启「Pip 演示模式」收起。')) +
      card('本机记忆', toggle('CompanionHabitsEnabled', '记住我的习惯') +
        toggle('CompanionPersonMemoryEnabled', '记住与人物的相处') + buttons(button('clear-memories', '清空记忆…', 'text')))],
    ['about', '关于', card('Unmute',
      '<div class="settings-about"><img src="AppIconAbout.png" alt="">' + status('version') + '</div>' +
      '<div class="service-head"><h3>本机数据目录</h3>' + button('open-data', '打开文件夹') + '</div><p id="dataDirectory" class="selectable"></p>' +
      buttons(button('licenses', '第三方许可', 'text')) +
      '<details><summary>更新日志</summary><p>新增双路录音状态、发言人核对、项目术语和长会分段。按 Ctrl+K 在本机搜索原话。可在下方高级选项检查或备份资料库。</p></details>') +
      advanced(tools(text('FfmpegPath', '自定义音频组件位置（可留空）'), 'ffmpeg-file', '导入…') +
        buttons(button('install', '下载备用组件（联网）'), button('cancel-install', '取消下载')) +
        buttons(button('ffmpeg-source', '来源', 'text'), button('ffmpeg-build', '构建来源', 'text'), button('ffmpeg-license', '许可', 'text')) +
        tools(text('ModelPath', '人物模型位置（可留空）', 'title="导入模型须通过版本校验。"'), 'model-file', '导入…') +
        pair(text('MatchThreshold', '匹配相似度阈值'), text('MatchMargin', '与第二名的分差')) +
        '<p class="muted">会议自动认人的相似度下限为 0.65，只有一位参考人物时再提高 0.08（最高 1）。自动学习下限为 0.73。两者都要求分差至少 0.10，并采用你设置的更严格条件。</p>' +
        '<h3>本机资料库</h3><p class="muted">备份含会议原文和人物资料，请妥善保管。录音、声纹音频、设置和密钥需另行保存。还原只生成独立副本。</p>' +
        buttons(button('database-check', '检查资料库'), button('database-backup', '备份资料库'),
          button('database-restore', '还原为副本…'), button('database-open', '打开备份目录')) + status('databaseStatus') +
        '<h3>问题反馈</h3>' +
        buttons(button('export-issue-log', '导出问题日志…', 'plain', '诊断包包含版本、系统信息、处理状态和错误记录。')) + status('issueExportStatus'), '高级选项')]
  ];

  const icons = {
    recording: '<rect x="9" y="3" width="6" height="12" rx="3"/><path d="M5 11a7 7 0 0 0 14 0M12 18v3"/>',
    speech: '<path d="M4 10v4m4-8v12m4-14v16m4-13v10m4-7v4"/>',
    minutes: '<rect x="5" y="3" width="14" height="18" rx="2"/><path d="M9 8h6m-6 4h6m-6 4h4"/>',
    calendar: '<rect x="3" y="5" width="18" height="16" rx="3"/><path d="M7 3v4m10-4v4M3 10h18"/>',
    assistant: '<path d="M6 16V9a6 6 0 0 1 12 0v7l2 2H4l2-2Zm4 5h4"/>',
    about: '<circle cx="12" cy="12" r="9"/><path d="M12 11v6m0-10v.2"/>'
  };
  $('#groups').innerHTML = groups.map(([id, label]) => `<button type="button" data-group="${id}" aria-controls="group-${id}">
    <svg class="i" viewBox="0 0 24 24" aria-hidden="true">${icons[id]}</svg>${label}</button>`).join('');
  $('#panels').innerHTML = groups.map(([id, label, contents]) => `<section id="group-${id}" class="settings-panel" aria-labelledby="heading-${id}" hidden>
    <header><h2 id="heading-${id}">${label}</h2></header>${contents}</section>`).join('');
  const calendarPanel = $('#group-calendar');
  const fields = $$('input,textarea,select', $('#panels'))
    .filter(field => !calendarPanel.contains(field) && !field.hasAttribute('data-capture') && !field.hasAttribute('data-model-for'));
  fields.forEach(field => { field.disabled = true; });
  $$('[data-capture], [data-capture-action]').forEach(field => { field.disabled = true; });
  const modelPickers = new Map([
    ['list-speech-models', { key: 'speechModels', field: 'AsrModel', inputs: ['ApiBaseUrl', 'Workspace', 'ApiKey'] }],
    ['list-text-models', { key: 'textModels', field: 'TextApiModel', inputs: ['TextApiBaseUrl', 'TextApiKey'] }]
  ]);
  const connectionServices = [
    ['speech', 'test-speech', '请先保存转写服务地址、模型和密钥。'],
    ['text', 'test', '更改服务地址后需重新填写密钥。']
  ];
  const pending = new Map();
  let flags = {};
  let editRevision = 0;
  let textServiceAddress;
  let actionActive = false;
  let testingAction = null;
  let activeGroup = 'recording';
  const calendar = createCalendarSettings(calendarPanel, renderSaveBar);

  const folders = () => $('#InputDirectories').value.split(/\r?\n/).filter(path => path.trim());
  function renderFolders() {
    const paths = folders();
    $('#folderList').innerHTML = paths.map((path, index) => `<li><span class="selectable">${esc(path)}</span>
      <button type="button" class="btn text sm" data-remove-folder="${index}" aria-label="移除 ${esc(path)}">移除</button></li>`).join('');
    $('#folderEmpty').hidden = paths.length > 0;
  }

  function openGroup(id) {
    if (!document.getElementById('group-' + id)) return;
    activeGroup = id;
    $$('[data-group]').forEach(item => item.setAttribute('aria-current', String(item.dataset.group === id)));
    $$('.settings-panel').forEach(panel => { panel.hidden = panel.id !== 'group-' + id; });
    $('#panels').scrollTop = 0;
    if (id === 'calendar') calendar.open();
    renderSaveBar();
  }

  const calendarSaveBar = () => activeGroup === 'calendar' && calendar.dirty;

  function renderSaveBar() {
    const showCalendar = calendarSaveBar();
    $('#draftCount').textContent = showCalendar ? '日历设置有未保存的更改' : flags.dirtyCount ? `${flags.dirtyCount} 项修改未保存` : '';
    $('#saveBar').hidden = !showCalendar && !flags.dirtyCount;
    $$('[data-action]', $('#saveBar')).forEach(item => {
      item.disabled = showCalendar ? calendar.busy : actionActive || !flags.editable;
    });
  }

  function renderModelPickers(next) {
    for (const [action, picker] of modelPickers) {
      const incoming = next?.[picker.key];
      if (incoming && (!picker.view || incoming.revision > picker.view.revision)) {
        picker.view = incoming;
        picker.error = '';
      }

      const editing = picker.inputs.some(name => pending.has(name));
      const view = editing ? null : picker.view;
      const loading = !editing && (!!picker.request || !!view?.loading);
      const message = document.getElementById(picker.field + 'Status');
      message.textContent = loading ? '正在获取模型列表…' : editing ? '' : picker.error || view?.message || '';
      message.dataset.tone = loading || editing ? '' : picker.error ? 'error' : view?.tone || '';

      const select = document.getElementById(picker.field + 'Options');
      const options = loading ? null : view?.options;
      if (picker.shownOptions !== options) {
        select.replaceChildren(new Option('请选择模型', ''));
        for (const [index, name] of (options || []).entries())
          select.add(new Option(view?.labels?.[index] || name, name));
        picker.shownOptions = options;
      }
      const draft = document.getElementById(picker.field).value;
      if (select.value !== draft) {
        select.value = draft;
        if (select.selectedIndex < 0) select.selectedIndex = 0;
      }
      select.closest('.model-options').hidden = !options?.length;
      select.disabled = actionActive || !flags.editable || !options?.length;
      $(`[data-action="${action}"]`).disabled = actionActive || !flags.editable || editing || loading || !view;
    }
  }

  function updateFlags(next) {
    if (!next) return;
    flags = next;
    fields.forEach(field => {
      field.disabled = actionActive || !(field.id.startsWith('Companion') ? flags.companionEditable : flags.editable);
      if (field.id === flags.invalid) field.setAttribute('aria-invalid', 'true');
      else field.removeAttribute('aria-invalid');
    });
    $$('[data-action]').forEach(item => {
      const action = item.dataset.action;
      if (modelPickers.has(action)) return;
      if (action === 'cancel-install') item.disabled = !flags.cancelInstall;
      else if (action.endsWith('-usage') || action === 'open-data') item.disabled = actionActive;
      else if (action === 'licenses') item.disabled = actionActive || !flags.licenses;
      else if (action.startsWith('database-')) item.disabled = actionActive || !flags.databaseActions;
      else if (action === 'export-issue-log') item.disabled = actionActive || !flags.exportIssueLog;
      else if (action === 'test-speech') item.disabled = actionActive || !flags.editable || !flags.testSpeech;
      else if (action === 'install') item.disabled = actionActive || !flags.editable || !flags.install;
      else if (action === 'test') item.disabled = actionActive || !flags.editable || !flags.test;
      else if (action === 'use-backup') item.disabled = actionActive || !flags.editable || !flags.canUseBackup || !$('#TextBackupModel').value.trim();
      else if (action === 'resume-text') item.disabled = actionActive || !flags.editable || !flags.textPauseReason;
      else if (action === 'clear-memories') item.disabled = actionActive || !flags.companionEditable;
      else item.disabled = actionActive || !flags.editable;
    });
    $$('[data-remove-folder]').forEach(item => { item.disabled = actionActive || !flags.editable; });
    $('#textPausePanel').hidden = !flags.textPauseReason;
    $('#textPauseStatus').textContent = flags.textPauseReason
      ? flags.textPauseReason + '。恢复后可发起新请求，失败项需手动重试。' : '';
    $('#folderGroup').setAttribute('aria-invalid', String(flags.invalid === 'InputDirectories'));
    for (const [id, action, hint] of connectionServices) {
      const button = $(`[data-action="${action}"]`);
      const testing = testingAction === action;
      const result = flags[id] || {};
      const message = document.getElementById(action + '-status');
      message.textContent = testing ? '正在测试连接…' : result.detail || result.label || '';
      message.dataset.tone = testing ? '' : result.tone || '';
      const description = [message.textContent, !testing && button.disabled && hint].filter(Boolean).join('。');
      button.closest('.service-head').title = description;
      button.setAttribute('aria-description', description);
    }
    renderSaveBar();
    renderModelPickers(flags);
  }

  function applyState(state) {
    if (!state) return;
    // A queued full form from the previous provider can arrive before or after
    // the URL acknowledgement. It must not restore the old backup or its button.
    if (state.flags?.textModels?.revision < modelPickers.get('list-text-models').view?.revision) {
      // Also restore controls if the stale form was the result of a completed action.
      updateFlags(flags);
      return;
    }
    for (const field of fields) {
      if (pending.has(field.id) || (field.id === 'TextBackupModel' && pending.has('TextApiBaseUrl'))) continue;
      const value = state.fields[field.id];
      if (field.type === 'checkbox') field.checked = value === true;
      else if (field.type === 'password') { if (!value) field.value = ''; }
      else if (String(value ?? '') !== field.value) field.value = value ?? '';
    }
    for (const key of ['dataDirectory', 'version'])
      document.getElementById(key).textContent = state[key] ?? '';
    for (const [id, key] of [['ApiKey', 'keyStatus'], ['TextApiKey', 'textKeyStatus']]) {
      const field = document.getElementById(id);
      field.title = state[key]?.startsWith('已保存') ? `${state[key]}。留空保留已保存的密钥。` : state[key] ?? '';
      field.setAttribute('aria-description', field.title);
    }
    textServiceAddress = $('#TextApiBaseUrl').value;
    const componentDetails = $('#group-about > details > summary');
    componentDetails.title = state.componentStatus ?? '';
    componentDetails.setAttribute('aria-description', componentDetails.title);
    $('#databaseStatus').textContent = state.databaseStatus ?? '';
    $('#databaseStatus').dataset.tone = state.databaseFailed ? 'error' : '';
    $('#issueExportStatus').textContent = state.issueExportStatus ?? '';
    $('#issueExportStatus').dataset.tone = state.issueExportTone ?? '';
    const paths = $('#InputDirectories').value;
    if ($('#folderList').dataset.paths !== paths) {
      renderFolders();
      $('#folderList').dataset.paths = paths;
    }
    updateFlags(state.flags);
  }

  function edit(field) {
    if (field.disabled) return;
    const value = field.type === 'checkbox' ? field.checked : field.tagName === 'SELECT' ? Number(field.value) : field.value;
    if (field.id === 'TextApiBaseUrl') {
      if (value === textServiceAddress) return;
      textServiceAddress = value;
      $('#TextBackupModel').value = '';
      $('[data-action=use-backup]').disabled = true;
    }
    const revision = ++editRevision;
    const request = bridge.call('edit', { name: field.id, value });
    pending.set(field.id, request);
    for (const picker of modelPickers.values()) {
      if (!picker.inputs.includes(field.id)) continue;
      picker.request = null;
      picker.error = '';
    }
    renderModelPickers();
    request.then(next => {
      if (revision === editRevision) updateFlags(next);
      else renderModelPickers(next);
    }).catch(error => toast(error.message, null, 'error')).finally(() => {
      if (pending.get(field.id) === request) pending.delete(field.id);
      renderModelPickers();
    });
  }

  async function fetchModels(action, picker) {
    if (actionActive || !bridge.available || !flags.editable || picker.request || !picker.view) return;
    const request = {};
    picker.request = request;
    picker.error = '';
    renderModelPickers();
    try {
      await Promise.all(pending.values());
      if (picker.request !== request || actionActive) return;
      const state = await bridge.call('action', `${action} ${picker.view.revision}`);
      if (picker.request === request) renderModelPickers(state?.flags);
    } catch {
      if (picker.request === request) picker.error = '暂时无法获取模型列表，可重试或手动输入。';
    } finally {
      if (picker.request === request) {
        picker.request = null;
        renderModelPickers();
      }
    }
  }

  async function act(action) {
    const modelPicker = modelPickers.get(action);
    if (modelPicker) { await fetchModels(action, modelPicker); return; }
    if (action === 'cancel-install') {
      try { await bridge.call('action', action); }
      catch (error) { toast(error.message, null, 'error'); }
      return;
    }
    if (actionActive || !bridge.available) return;
    const connection = connectionServices.find(([, testAction]) => testAction === action);
    const testButton = connection && $(`[data-action="${action}"]`);
    if (testButton) { testingAction = action; testButton.textContent = '正在测试…'; }
    actionActive = true;
    updateFlags(flags);
    let state;
    try {
      await Promise.all(pending.values());
      state = await bridge.call('action', action);
      if (!state) return;
      if (['save', 'cancel', 'install', 'clear-asr-key', 'use-backup', 'resume-text'].includes(action) && state.notice)
        toast(state.notice, null, state.flags.invalid ? 'error' : undefined);
    } catch (error) {
      toast(error.message, null, 'error');
    } finally {
      if (testButton) { testingAction = null; testButton.textContent = '测试连接'; }
      actionActive = false;
      if (state) applyState(state);
      else updateFlags(flags);
      const invalid = flags.invalid === 'InputDirectories' ? $('#folderGroup') : document.getElementById(flags.invalid);
      if (invalid) {
        openGroup(invalid.closest('.settings-panel').id.slice('group-'.length));
        const details = invalid.closest('details');
        if (details) details.open = true;
        invalid.focus();
      }
    }
  }

  $('#groups').addEventListener('click', event => {
    const item = event.target.closest('[data-group]');
    if (item) openGroup(item.dataset.group);
  });
  let captureBusy = false;
  bridge.on('capture-settings', state => {
    const select = $('[data-capture="microphoneDeviceId"]');
    select.replaceChildren(...state.microphones.map(m => new Option(m.name, m.id)));
    $$('[data-capture]').forEach(field => {
      const name = field.dataset.capture, value = name === 'muted' ? state.muted : state.options?.[name];
      field.disabled = captureBusy || !state.available || state.saving || (name === 'muted' && !state.recording);
      if (field.type === 'checkbox') field.checked = value === true; else field.value = value ?? '';
    });
    const learning = state.options?.meetingPageSpeakerLabelsEnabled && state.options?.learnVoiceFromMeetingPage;
    const write = $('[data-capture="writeMeetingPageVoices"]');
    write.disabled ||= !learning;
    $('#learningMode').textContent = !learning ? '开启自动标注和声纹学习后，可以先模拟判断。'
      : write.checked ? '正在本机学习。首次仅建候选，另一场验证后启用。'
      : '仅模拟，不写入声纹库。请在「人物 → 声纹学习记录」核对本次启动后的结果。';
    $('#captureUnavailable').hidden = state.available;
    $$('[data-capture-action]').forEach(b => b.disabled = captureBusy || !state.available || state.saving);
  });
  async function captureCall(method, args) {
    if (captureBusy) return;
    captureBusy = true;
    $$('[data-capture], [data-capture-action]').forEach(e => e.disabled = true);
    try { await bridge.call(method, args); } catch (error) { toast(error.message, null, 'error'); }
    finally { captureBusy = false; await bridge.call('capture-refresh'); }
  }
  $('#panels').addEventListener('input', event => {
    const field = event.target;
    if (calendarPanel.contains(field)) return;
    if (field.hasAttribute('data-capture')) void captureCall('capture-edit', { name: field.dataset.capture, value: field.type === 'checkbox' ? field.checked : field.value });
    else if (!field.hasAttribute('data-model-for')) edit(field);
  });
  $('#panels').addEventListener('change', event => {
    const field = event.target;
    if (!field.dataset.modelFor || field.disabled || !field.value) return;
    const editor = document.getElementById(field.dataset.modelFor);
    editor.value = field.value;
    edit(editor);
  });
  $('#folderList').addEventListener('click', event => {
    const remove = event.target.closest('[data-remove-folder]');
    if (!remove || remove.disabled) return;
    const index = Number(remove.dataset.removeFolder);
    const field = $('#InputDirectories');
    field.value = folders().filter((_, position) => position !== index).join('\n');
    edit(field);
    renderFolders();
    $('#folderList').dataset.paths = field.value;
    ($$('[data-remove-folder]')[Math.min(index, folders().length - 1)] || $('[data-action="input-folder"]')).focus();
  });
  document.addEventListener('click', event => {
    const capture = event.target.closest('[data-capture-action]');
    if (capture) void captureCall('capture-action', capture.dataset.captureAction);
    const item = event.target.closest('[data-action]');
    if (!item || item.disabled) return;
    if (calendarSaveBar() && item.closest('#saveBar')) {
      if (item.dataset.action === 'save') calendar.save();
      else calendar.cancel();
    } else void act(item.dataset.action);
  });
  document.addEventListener('keydown', event => {
    if (event.ctrlKey && event.key.toLowerCase() === 's') {
      event.preventDefault();
      if (calendarSaveBar()) calendar.save();
      else if (flags.dirtyCount && flags.editable) void act('save');
    }
  });
  bridge.on('settings', applyState);
  bridge.on('group', openGroup);
  openGroup('recording');
  if (bridge.available) void bridge.ready();
})();
