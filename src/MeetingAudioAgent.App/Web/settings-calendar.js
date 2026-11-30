(() => {
  const providers = [
    { id: 'Feishu', name: '飞书', host: 'caldav.feishu.cn' },
    { id: 'DingTalk', name: '钉钉', host: 'calendar.dingtalk.com', from: '飞书、企业微信' },
    { id: 'WeCom', name: '企业微信', host: 'caldav.wecom.work', from: '飞书、钉钉' }
  ];

  function accountFields({ id, name, host }) {
    return `<details class="calendar-account" data-provider="${id}">
      <summary><span>${name}</span></summary>
      <div class="calendar-account-fields">
        <label class="settings-field">CalDAV 服务器或日历地址（HTTPS）
          <input data-calendar="calendarUrl" type="url" autocomplete="off" spellcheck="false" maxlength="2048" placeholder="https://${host}/…" title="若服务器有多个日历，可填写具体日历地址。" disabled></label>
        <div class="settings-pair">
          <label class="settings-field">CalDAV 账户名<input data-calendar="userName" autocomplete="off" spellcheck="false" maxlength="256" disabled></label>
          <label class="settings-field">CalDAV 授权码<input data-calendar="password" type="password" autocomplete="new-password" maxlength="4096" disabled></label>
        </div>
        <button type="button" class="btn text" data-calendar-remove aria-label="移除${name}连接" disabled hidden>移除连接</button>
      </div>
    </details>`;
  }

  window.calendarSettingsContent = () => `
    <div class="calendar-settings-header">
      <label class="settings-toggle"><input type="checkbox" role="switch" id="CalendarEnabled" disabled><span>启用日历同步</span></label>
      <button type="button" class="btn plain" id="CalendarSyncNow" disabled>立即同步</button>
    </div>
    <section class="card">
      <h2>日程来源</h2>
      <div class="calendar-accounts">${providers.map(accountFields).join('')}</div>
    </section>
    <section class="card">
      <h2>忙碌占位</h2>
      ${providers.filter(provider => provider.from).map(({ id, name }) => `<div class="calendar-target">
        <label class="settings-toggle"><input type="checkbox" role="switch" data-calendar-target="${id}" disabled><span>同步占位到${name}</span></label>
      </div>`).join('')}
      <label class="settings-field">占位标题
        <select id="CalendarTitleFormat" disabled>
          <option value="busy">仅显示忙碌与来源</option><option value="original">使用原会议名称</option>
        </select>
      </label>
    </section>`;

  window.createCalendarSettings = (panel, onDraftChanged) => {
    const find = selector => panel.querySelector(selector);
    const enabled = find('#CalendarEnabled'), format = find('#CalendarTitleFormat'), syncNow = find('#CalendarSyncNow');
    const accounts = providers.map(provider => {
      const row = find(`[data-provider="${provider.id}"]`);
      return {
        ...provider, summary: row.querySelector('summary'),
        url: row.querySelector('[data-calendar="calendarUrl"]'), user: row.querySelector('[data-calendar="userName"]'),
        password: row.querySelector('[data-calendar="password"]'), remove: row.querySelector('[data-calendar-remove]'),
        target: find(`[data-calendar-target="${provider.id}"]`)
      };
    });
    let saved, statuses = [], backgroundError, busy = false, dirty = false;
    const readAccount = ({ id, url, user, password, target }) => ({
      provider: id,
      calendarUrl: url.value.trim(),
      userName: user.value.trim(),
      password: password.value,
      writeBusy: target?.checked === true
    });
    const savedAccount = id => saved?.accounts.find(account => account.provider === id);
    const accountChanged = ({ provider, calendarUrl, userName, password, writeBusy }) => {
      const last = savedAccount(provider);
      return calendarUrl !== (last?.calendarUrl ?? '') || userName !== (last?.userName ?? '')
        || password.length !== 0 || writeBusy !== (last?.writeBusy === true);
    };

    function render() {
      const canEdit = !!saved?.editable && !busy;
      enabled.disabled = format.disabled = !canEdit;
      syncNow.disabled = !canEdit || !saved.enabled || dirty || !saved.accounts.length;
      const recent = statuses.map(item => item.lastSuccess).filter(Boolean).sort().at(-1);
      const syncDescription = backgroundError || (saved?.editable === false ? '离线预览 · 日历设置不可修改' :
        saved?.enabled ? `每 15 分钟自动同步${recent ? ` · 最近成功 ${recent}` : ''}` : '日历同步已关闭');
      syncNow.closest('.calendar-settings-header').title = syncDescription;
      syncNow.setAttribute('aria-description', syncDescription);
      for (const account of accounts) {
        const last = savedAccount(account.id);
        const next = readAccount(account);
        const state = statuses.find(item => item.provider === account.id);
        const dirtyAccount = accountChanged(next);
        const error = saved?.enabled && last ? state?.error : null;
        account.summary.title = dirtyAccount ? '待保存' : !last ? '未配置' : !saved?.enabled ? '已配置' :
          error ? `${error}${state.lastSuccess ? ` · 上次成功 ${state.lastSuccess}` : ''}` :
          state?.lastSuccess ? `上次读取 ${state.lastSuccess}` : '已配置 · 尚未同步';
        account.summary.setAttribute('aria-description', account.summary.title);
        account.url.disabled = account.user.disabled = account.password.disabled = !canEdit;
        const sameAccount = next.calendarUrl === last?.calendarUrl && next.userName === last?.userName;
        account.password.placeholder = last?.hasPassword && sameAccount ? '留空保留已保存的授权码' : '';
        account.remove.disabled = !canEdit;
        account.remove.hidden = !(last || next.calendarUrl || next.userName || next.password);
        if (account.target) {
          account.target.disabled = !canEdit || !enabled.checked || !next.calendarUrl || !next.userName;
          const writeError = saved?.enabled && last?.writeBusy ? state?.writeError : null;
          const changed = next.writeBusy !== (last?.writeBusy === true);
          const writeSetting = !last ? '请先连接日历' : !next.writeBusy ? '已关闭' : saved.enabled ? '已开启' : '已暂停';
          const windowCheck = state?.writeWindowReadAt && saved?.enabled && last?.writeBusy ? ` · 占位时段已读取 ${state.writeWindowReadAt}` : '';
          const detail = changed ? '待保存' : writeError || writeSetting + windowCheck;
          const hint = `来自${account.from}的会议。${detail}。关闭后保留已有占位。`;
          account.target.closest('label').title = hint;
          account.target.setAttribute('aria-description', hint);
        }
      }
    }

    function setDirty(value) {
      if (dirty === value) return;
      dirty = value;
      void bridge.call('calendar-draft', value).catch(() => {});
      onDraftChanged();
    }

    function edit() {
      if (!saved || busy) return;
      setDirty(enabled.checked !== saved.enabled || (format.value === 'original') !== saved.includeOriginalTitle || accounts.some(account => accountChanged(readAccount(account))));
      render();
    }

    function restore() {
      if (!saved) return;
      enabled.checked = saved.enabled;
      format.value = saved.includeOriginalTitle ? 'original' : 'busy';
      for (const account of accounts) {
        const last = savedAccount(account.id);
        account.url.value = last?.calendarUrl ?? '';
        account.user.value = last?.userName ?? '';
        account.password.value = '';
        if (account.target) account.target.checked = last?.writeBusy === true;
      }
      setDirty(false);
      render();
    }

    async function run(operation) {
      if (busy || !bridge.available) return;
      busy = true;
      render();
      onDraftChanged();
      try { await operation(); }
      catch (error) { toast(error.message || '日历操作暂未完成，请重试。', null, 'error'); }
      finally { busy = false; render(); onDraftChanged(); }
    }

    function applyStatus(status) {
      statuses = status?.providers ?? [];
      backgroundError = status?.backgroundError;
    }

    function apply(form) {
      if (!form) return;
      saved = form;
      applyStatus(form.syncStatus);
      restore();
    }

    const actions = {
      get dirty() { return dirty; },
      get busy() { return busy; },
      open() {
        if (!saved) void run(async () => apply(await bridge.call('calendar-read')));
      },
      save() {
        if (!dirty || !saved?.editable) return;
        void run(async () => {
          const form = await bridge.call('calendar-save', {
            enabled: enabled.checked,
            includeOriginalTitle: format.value === 'original',
            accounts: accounts.map(readAccount)
          });
          if (!form) return;
          apply(form);
          toast('日历设置已保存。');
        });
      },
      cancel() { if (!busy) restore(); }
    };

    panel.addEventListener('input', edit);
    for (const account of accounts) account.remove.addEventListener('click', () => {
      account.url.value = account.user.value = account.password.value = '';
      if (account.target) account.target.checked = false;
      edit();
      account.url.focus();
    });
    syncNow.addEventListener('click', () => {
      if (syncNow.disabled) return;
      void run(async () => {
        syncNow.textContent = '正在同步…';
        try {
          const result = await bridge.call('calendar-sync');
          if (!result) return;
          applyStatus(result.status);
          if (result.alreadyRunning) {
            toast('后台正在同步日历，稍后自动更新。', null, 'info');
            return;
          }
          const providersToCheck = statuses.filter(state => state.error || state.writeError)
            .map(state => providers.find(provider => provider.id === state.provider)?.name)
            .filter(Boolean);
          if (backgroundError) toast(backgroundError, null, 'error');
          else if (providersToCheck.length) toast(`同步结束，请检查${providersToCheck.join('、')}日历。`, null, 'error');
          else toast('日历已同步。');
        } finally {
          syncNow.textContent = '立即同步';
        }
      });
    });
    bridge.on('calendar-status', next => { applyStatus(next); render(); });
    bridge.on('calendar-discard', actions.cancel);
    return actions;
  };
})();
