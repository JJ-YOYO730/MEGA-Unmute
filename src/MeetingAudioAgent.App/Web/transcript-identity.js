'use strict';

// Only stable IDs are sent to the host. Indices belong to a single transcript snapshot.
let panel = null;
(() => {
    let side, body, foot, busy = false;
    const sampleCounts = new WeakMap();
    const PAGE = 80;
    const esc = value => escape(String(value ?? ''));
    const color = p => 'p' + (Number.isInteger(p) ? p % 6 : 0);
    const nameOf = i => names[lines[i].p] || '未命名';
    const canPlay = i => lines[i].valid && !doc.noAudio;
    const sampleReason = i => !lines[i].learn ? lines[i].reason || '不适合学习'
        : Math.round((lines[i].b - lines[i].a) * 1000) < 2500 ? '不足 2.5 秒' : '';
    const stamp = i => lines[i].valid ? time(lines[i].a) : '无时间';
    const initial = name => esc(/^说话人\s*(\d+)$/.exec(name)?.[1] || Array.from(name)[0]);
    const report = error => toast(error?.message || String(error));
    const undoNote = '恢复上次归属和锁定，尝试暂停新增样本。新建人物会保留，旧样本不会自动恢复。';

    function initIdentity() {
        if (side) return;
        side = $('#identity');
        body = $('#panelBody');
        foot = $('#panelFoot');
        $('#batch').onclick = () => {
            if (panel?.kind === 'assign') return switchScope('manual');
            openVisible(true);
        };
        $('#sampleBook').onclick = () => openBook();
        $('#identityClose').onclick = () => closeIdentity();
        $('#undoAssign').onclick = () => {
            if (doc?.canUndo) write('undoAssign', {});
        };
        const footer = $('footer');
        if (footer) new ResizeObserver(() => {
            document.documentElement.style.setProperty('--playerH', footer.offsetHeight + 'px');
        }).observe(footer);
        $('#list').addEventListener('change', e => {
            if (e.target.matches('.rowPick')) pick(+e.target.dataset.pick, e.target.checked);
        });
        side.addEventListener('click', clicked);
        side.addEventListener('change', changed);
    }

    function identityHead(i) {
        const l = lines[i], name = nameOf(i);
        const label = '标记说话人 · ' + esc(name);
        const tip = l.speakerTip ? esc(l.speakerTip) : label;
        const badge = l.locked
            ? `<button class="idBadge locked" aria-label="已锁定" title="已锁定，批量归属会跳过本句">${icon('locked')}<span>已锁定</span></button>`
            : l.manual ? `<button class="idBadge marked" title="已人工确认">${icon('check')}<span>已确认</span></button>` : '';
        return `<input type="checkbox" class="rowPick" data-pick="${i}" aria-label="选择第 ${i+1} 句" hidden>
            <button class="avatar ${color(l.p)}" aria-label="${label}" title="${label}">${initial(name)}</button>
            <div class="rowhead"><button class="person" title="${tip}" aria-label="${label}"><span>${esc(name)}</span>${icon('chev')}</button>${badge}`;
    }

    // Carry the form over only when all of its selection indices and
    // eligibility checks still refer to the very same assignment targets.
    function retainAssignment(next) {
        if (busy || panel?.kind !== 'assign' || panel.docId !== next.id || panel.source !== lines) return false;
        const compatible = !next.readOnly && next.noAudio === doc.noAudio &&
            JSON.stringify(next.people) === JSON.stringify(doc.people) &&
            JSON.stringify(next.names) === JSON.stringify(doc.names) &&
            next.lines.length === lines.length && next.lines.every((line, i) => {
                const old = lines[i];
                return ['uid','group','p','personId','a','b','t','valid','locked','manual','bulk','learn','reason']
                    .every(key => line[key] === old[key]) && JSON.stringify(line.rejected) === JSON.stringify(old.rejected)
                    && JSON.stringify(line.match) === JSON.stringify(old.match);
            });
        if (!compatible) toast('本场发言或人物已变化，请重新核对归属。');
        return compatible;
    }

    function identityUI() {
        if (!side || !doc) return;
        if (panel && (panel.docId !== doc.id || panel.source !== lines)) dismiss();
        $('#sampleN').textContent = sampleCounts.get(lines) ?? doc.sampleCount ?? '';
        $('#sampleBook').disabled = busy;
        $('#undoAssign').hidden = !doc.canUndo || doc.readOnly;
        $('#undoAssign').disabled = busy;
        $('#undoAssign').title = undoNote;
        $('#batch').disabled = busy || doc.readOnly || !lines.length;
        $('#batch').title = doc.readOnly ? '只读模式下不能更改人物归属' : '手动多选，也可切换为本句或同一原始声音组';
        $('#batch').setAttribute('aria-expanded', String(panel?.kind === 'assign'));
        $('#batch').setAttribute('aria-controls', 'identity');
    }

    function show(title, state) {
        if (hearing) endAudition();
        panel = { ...state, docId: doc.id, source: lines, page: 0 };
        $('#panelTitle').textContent = title;
        side.hidden = false;
        document.body.classList.add('withPanel');
        body.scrollTop = 0;
        foot.scrollTop = 0;
        identityUI();
    }

    function dismiss() {
        if (!panel) return;
        panel = null;
        if (hearing) endAudition();
        side.hidden = true;
        document.body.classList.remove('withPanel');
        body.replaceChildren();
        foot.replaceChildren();
        identityUI();
        markVisibleRows();
    }

    function closeIdentity() {
        if (!busy) dismiss();
    }

    function setBusy(value) {
        busy = side.inert = value;
        if (busy) side.setAttribute('aria-busy', 'true');
        else side.removeAttribute('aria-busy');
        $('#identityClose').disabled = busy;
        for (const button of $$('#lines .person, #lines .avatar, #lines .assignInline, #lines .markSpeaker, #lines .idBadge'))
            button.disabled = busy || !!doc?.readOnly;
        if (panel?.kind === 'assign') {
            $('#cancelAssign').disabled = busy;
            markVisibleRows();
            preview();
        }
        const remove = $('#confirmRemoveSample');
        if (remove) {
            remove.disabled = busy;
            remove.textContent = busy ? '正在移除…' : '确认删除样本';
        }
        identityUI();
    }

    async function write(method, args) {
        if (busy || !doc || doc.readOnly) return;
        const recording = doc.id, filter = panel?.filter, page = panel?.page;
        const target = method === 'assign' ? plan().name : '';
        if (hearing) endAudition();
        setBusy(true);
        let result;
        try {
            result = await request(method, args);
            if (doc?.id !== recording) return;
            sampleCounts.delete(lines);
            dismiss();
            await reloadDoc();
        } catch (error) {
            if (error.name === 'AbortError') return;
            if (result) toast('操作已保存，但刷新失败。请重新打开转写。' + (error.message || ''));
            else report(error);
            return;
        } finally {
            setBusy(false);
        }
        if (doc?.id !== recording) return;
        if (method === 'removeSample') openBook(filter, page);
        if (method === 'assign') {
            const note = args.learnIds.length ? '' : '本次未学习新声纹。';
            toast(`${target} · ${result.message}${note}`);
        } else toast(result.message);
    }

    // A speaker rejected on an individual line must not be applied there in bulk.
    function blocked(i) {
        const l = lines[i];
        if (l.locked) return '已锁定';
        if (l.manual) return '已确认';
        if (!l.bulk) return '需逐句核对';
        if (!panel.creating && l.rejected?.includes(panel.target)) return '已排除此人';
        return '';
    }

    function openVisible(batch) {
        const shown = doc ? ids() : [];
        if (!shown.length) return toast('当前筛选下没有发言，请调整筛选后再标记。');
        openAssign(shown.includes(current) ? current : shown[0], batch);
    }

    function openAssign(i, batch = false) {
        if (busy) return toast('正在保存人物归属，请稍候。');
        if (!doc || !lines[i]) return;
        if (doc.readOnly) return toast('只读模式下不能更改人物归属。');
        const line = lines[i];
        const original = line.group ? lines.filter(l => l.group === line.group).map(l => l.id) : [];
        const target = !batch && doc.people.some(p => p.id === line.personId) ? line.personId : '';
        show('标记说话人', {
            kind: 'assign', i, original, target, scope: batch ? 'manual' : 'one',
            creating: false, newName: '', lock: true, learn: false, unlock: false,
            picks: new Set(batch ? [] : [i]), omit: new Set(), query: '', reviewPicks: false,
            outsideApproval: null
        });
        drawAssignment();
    }

    function plan(shown = ids()) {
        const s = panel, one = s.scope === 'one';
        const raw = one ? [s.i] : s.scope === 'group' ? s.original : [...s.picks].sort((a,b) => a-b);
        const chosen = raw.filter(i => one ? (!lines[i].locked || s.unlock) : !blocked(i));
        const learn = s.learn ? chosen.filter(i => !sampleReason(i) && !s.omit.has(i)) : [];
        const existing = doc.people.find(p => p.id === s.target);
        const name = s.creating ? s.newName.trim() : existing?.name || '';
        const duplicate = s.creating && name && doc.people.some(p => p.name.trim().toLowerCase() === name.toLowerCase());
        const visible = new Set(shown);
        const outside = chosen.filter(i => !visible.has(i));
        // Approval is valid for this exact target, set of lines and learning choices.
        // Indices stay stable only for the host snapshot retained by retainAssignment.
        const approval = outside.length ? JSON.stringify([s.scope, s.creating, s.target, name, s.lock, chosen, learn, outside]) : null;
        return { chosen, learn, name, duplicate, outside, approval, skipped: raw.length - chosen.length };
    }

    function markVisibleRows(selected) {
        if (panel && (panel.docId !== doc?.id || panel.source !== lines)) return dismiss();
        const assignment = panel?.kind === 'assign';
        const manual = assignment && panel.scope === 'manual';
        if (assignment && panel.visible !== ids().join(',')) {
            panel.page = 0;
            return refreshPicks();
        }
        selected ??= new Set(assignment ? plan().chosen : []);
        document.body.classList.toggle('selecting', manual);
        for (const cb of $$('#lines .rowPick')) {
            const el = cb.closest('.line'), i = +el.dataset.id;
            if (!lines[i]) continue;
            cb.hidden = !manual;
            cb.checked = selected.has(i);
            cb.disabled = !manual || busy || !!blocked(i);
            cb.title = manual ? blocked(i) : '';
            el.classList.toggle('picked', cb.checked);
            el.classList.toggle('anchorLine', assignment && !manual && i === panel.i);
        }
    }

    function drawAssignment() {
        const s = panel, i = s.i, l = lines[i], name = nameOf(i);
        const scopes = [['One','仅本句'],['Group','同原始声音组'],['Manual','手动多选']];
        const hasGroup = s.original.length > 0;
        const searchable = !!doc.people.length && !s.creating;
        const hint = s.scope === 'one' && l.match && !l.locked && !l.manual ? l.match : null;
        const proposal = hint ? '<div class="reviewMatch"><span>'+esc(hint.reason)+'</span>'+
            '<button id="useMatch" class="textbtn" title="仅填入所选人物，需要另行确认">'+
            (hint.personId?'选用':'填入新姓名')+'「'+esc(hint.name)+'」</button></div>' : '';
        $('#panelTitle').textContent = '标记说话人';
        body.innerHTML = `<div class="sourceInfo ${color(l.p)}">
            <div class="miniAv">${initial(name)}</div>
            <div class="srcName">${s.scope === 'manual' ? '<span class="referenceLabel">参照句</span>' : ''}<strong title="${esc(name)}">${esc(name)}</strong> <time>${stamp(i)}</time>
            <div>${hasGroup ? `原始声音组 · ${s.original.length} 句` : '本句没有声音组'}</div></div>
            <button id="hearOne" data-hear="one" class="textbtn" ${canPlay(i) ? '' : 'disabled'}>${icon('play')}听本句</button>
            <button id="hearGroup" data-hear="group" class="textbtn" ${s.original.some(canPlay) ? '' : 'disabled'}>${icon('headphones')}连听本组</button>
            </div>
            <div class="blockTitle"><strong>归属给</strong><button class="textbtn" id="newPerson">${s.creating ? '选择已有人物' : icon('add')+'新建人物'}</button></div>
            ${proposal}<div class="targetPicker"><input id="identityFilter" type="search" aria-label="搜索已有姓名" placeholder="搜索姓名" value="${esc(s.query)}" autocomplete="off" ${searchable ? '' : 'hidden'}>
            <select id="targetPerson" aria-label="归属人物" ${s.creating ? 'hidden' : ''}></select></div>
            <input id="personName" maxlength="80" placeholder="填写新人物姓名" aria-label="新人物姓名" value="${esc(s.newName)}" ${s.creating ? '' : 'hidden'}>
            <div class="blockTitle scopeTitle"><strong>应用范围</strong><span id="scopeCount"></span></div>
            <div class="scopeBar" role="group" aria-label="标记范围">${scopes.map(([key,label]) => `<button id="scope${key}" data-scope="${key.toLowerCase()}" aria-pressed="${key.toLowerCase() === s.scope}" ${key === 'Group' && !hasGroup ? 'disabled title="没有可靠的声音组信息"' : ''}>${label}</button>`).join('')}</div>
            <div id="rangeHelp"></div><div class="pickActions"><button class="textbtn" id="hearPicks" data-hear="picked"></button><span id="pickTools"></span></div>
            <div id="selectActions" hidden></div>
            <div id="pickList" class="${s.scope}"></div><div id="pickPager" class="idPager"></div>`;
        foot.innerHTML = `<div class="flags">
            <label><input id="lockPerson" type="checkbox" ${s.lock ? 'checked' : ''}>锁定人物归属</label>
            <label><input id="learnVoice" type="checkbox" ${s.learn ? 'checked' : ''}>声纹学习（可选）</label></div>
            <div id="learnInfo"></div>
            <div id="outsideWarning" hidden><label><input id="confirmOutside" type="checkbox"><span></span></label>
                <button class="textbtn" id="removeOutside">取消筛选外勾选</button></div>
            <div id="commitInfo" role="status"></div>
            <div class="panelBtns"><button id="cancelAssign" class="outlined">取消</button>
            <button id="assignApply" class="primary">确认归属</button></div>`;
        $('#personName').oninput = e => { s.newName = e.target.value; preview(); };
        const search = $('#identityFilter');
        search.oninput = () => {
            s.query = search.value;
            renderPeopleOptions();
        };
        search.onkeydown = e => {
            const select = $('#targetPerson');
            if (e.isComposing || e.key !== 'Enter' || select.disabled) return;
            e.preventDefault();
            if (select.options.length === 2) {
                select.selectedIndex = 1;
                select.dispatchEvent(new Event('change', {bubbles:true}));
            }
            select.focus();
        };
        renderPeopleOptions();
        refreshPicks();
    }

    function renderPeopleOptions() {
        const s = panel, select = $('#targetPerson');
        const query = s.query.trim().toLowerCase();
        const matches = doc.people.filter(p => p.name.toLowerCase().includes(query));
        const label = !doc.people.length ? '暂无人物，请先新建' : !matches.length ? '没有匹配人物'
            : query ? `选择人物（${matches.length}）` : '选择人物';
        select.replaceChildren(new Option(label, ''), ...matches.map(p => new Option(p.name, p.id)));
        select.disabled = !matches.length;
        select.value = s.target;
        if (select.selectedIndex < 0) {
            select.value = s.target = '';
            if (hearing?.key === 'picked') endAudition();
            refreshPicks();
        }
        select.title = select.selectedOptions[0]?.textContent || '';
    }

    function pageOf(items, pager) {
        const pages = Math.ceil(items.length / PAGE);
        panel.page = Math.max(0, Math.min(panel.page, pages - 1));
        pager.hidden = pages <= 1;
        pager.innerHTML = pages <= 1 ? '' :
            `<button class="textbtn" data-turn="-1" ${panel.page === 0 ? 'disabled' : ''}>上一页</button>
            <span>第 ${panel.page+1} / ${pages} 页</span>
            <button class="textbtn" data-turn="1" ${panel.page === pages-1 ? 'disabled' : ''}>下一页</button>`;
        return items.slice(panel.page * PAGE, (panel.page+1) * PAGE);
    }

    function pick(i, on) {
        if (busy || panel?.scope !== 'manual' || !lines[i] || blocked(i)) return;
        if (hearing?.key === 'picked') endAudition();
        if (on) panel.picks.add(i);
        else panel.picks.delete(i);
        refreshPicks();
    }

    function pickRow(i, selected, outside) {
        const s = panel, line = lines[i];
        const reason = s.scope === 'one' ? (!selected ? '已锁定' : '') : blocked(i);
        let flag = '';
        if (reason || (selected && s.learn && sampleReason(i))) {
            const why = esc(reason || sampleReason(i));
            flag = `<small class="skip" title="${why}">${why}</small>`;
        } else if (selected && s.learn) {
            flag = `<label class="sampleChoice" title="选择是否学习此句，不影响人物归属">
                <input type="checkbox" class="takeSample" data-index="${i}" aria-label="学习第 ${i+1} 句的样本" ${s.omit.has(i) ? '' : 'checked'}>学习</label>`;
        }
        const check = s.scope === 'manual' ? `<input type="checkbox" data-index="${i}" class="pickCheck" aria-label="勾选第 ${i+1} 句"
            ${reason ? 'disabled' : ''} ${selected ? 'checked' : ''}>` : '';
        return `<div class="pickRow ${color(line.p)}${selected ? ' chosen' : ''}" data-line="${i}">
            ${check}<button class="listenPick" data-single="${i}" aria-label="试听第 ${i+1} 句" ${canPlay(i) ? '' : 'disabled'}>${icon('play')}${stamp(i)}</button>
            <span class="pickText" title="${esc(nameOf(i) + ' · ' + line.t)}">${outside ? '<small class="outsideTag">筛选外</small>' : ''}<b>${esc(nameOf(i))}</b> ${esc(line.t)}</span>${flag}</div>`;
    }

    function refreshPicks() {
        const s = panel, manual = s.scope === 'manual', group = s.scope === 'group';
        const shown = ids(), state = plan(shown);
        const { chosen, skipped, outside } = state;
        const selection = new Set(chosen), hidden = new Set(outside);
        const old = $('#pickList').scrollTop;
        s.visible = shown.join(',');
        if (!chosen.length) s.reviewPicks = false;
        const blockedOne = lines[s.i].locked && !s.unlock;
        const skippedHint = skipped ? ` 跳过 ${skipped} 句已锁定、已确认或需单独核对的发言。` : '';
        $('#rangeHelp').innerHTML = group ? '原始声音组由系统按声音相似度划分，可能包含不同人。请先连听核对。' + skippedHint
            : manual ? '在原文或下方勾选，换页和筛选会保留选择。' + skippedHint
            : blockedOne ? '本句已锁定。<button class="textbtn" id="allowChange">允许改单句</button>'
            : s.unlock ? '本次允许修改，保存时以锁定选项为准。' : '只标记当前句，同组其他发言保持原样。';
        $('#scopeCount').textContent = `已选 ${chosen.length} 句` + (outside.length ? ` · 筛选外 ${outside.length} 句` : '');
        $('.pickActions').hidden = !manual && !group;
        const count = chosen.filter(canPlay).length;
        const play = $('#hearPicks');
        play.innerHTML = icon('play') + `连听所选（${count}）`;
        play.dataset.initial = play.innerHTML;
        play.disabled = !count;
        $('#pickTools').innerHTML = manual
            ? `<button id="reviewPicks" class="textbtn" aria-pressed="${s.reviewPicks}" ${chosen.length ? '' : 'disabled'}>${s.reviewPicks ? '返回筛选结果' : '只看已选'}</button>
               <button class="textbtn" id="unpick" ${s.picks.size ? '' : 'disabled'}>清空</button>`
            : group ? '<button class="textbtn" id="customize">调整选句</button>' : '';
        const rows = manual ? (s.reviewPicks ? chosen : shown) : group ? s.original : [s.i];
        const page = pageOf(rows, $('#pickPager'));
        const actions = $('#selectActions');
        actions.hidden = !manual || s.reviewPicks;
        if (!actions.hidden) {
            const onPage = page.filter(i => !blocked(i)).length;
            const eligible = shown.filter(i => !blocked(i)).length;
            actions.innerHTML = `<button id="checkPage" class="textbtn" ${onPage ? '' : 'disabled'}>选本页 ${onPage} 句</button>
                <button id="checkShown" class="textbtn" ${eligible ? '' : 'disabled'}>选全部筛选结果 ${eligible} 句</button>`;
        }
        $('#pickList').innerHTML = page.map(i => pickRow(i, selection.has(i), hidden.has(i))).join('') ||
            '<p class="intro">当前筛选下没有发言。请调整筛选或查看已选句。</p>';
        $('#pickList').scrollTop = old;
        markVisibleRows(selection);
        preview(state);
        auditionUI(true);
    }

    function preview(state = plan()) {
        const s = panel, { chosen, learn, name, duplicate, outside, approval } = state;
        const n = chosen.length, groups = new Set(chosen.map(i => lines[i].group).filter(Boolean)).size;
        const mixedNames = new Set(chosen.map(i => lines[i].p)).size > 1;
        const change = chosen.some(i => lines[i].personId && (s.creating || lines[i].personId !== s.target));
        const info = learn.length ? `本机从 ${learn.length} 句提取合格样本，可逐句取消。`
            : s.learn ? '未选学习片段。请选择至少 2.5 秒的清晰单人发言。' : '仅标记人物，不学习新声纹。';
        $('#learnInfo').textContent = (mixedNames ? '包含不同发言人，请核对。' : '') + info + (change ? '改派可能暂停或重建原样本。' : '');
        if (s.outsideApproval !== approval) s.outsideApproval = null;
        $('#outsideWarning').hidden = !outside.length;
        $('#confirmOutside').checked = !!approval && s.outsideApproval === approval;
        const learning = new Set(learn);
        const hiddenSamples = outside.filter(i => learning.has(i)).length;
        $('#outsideWarning span').textContent = `确认标记筛选外 ${outside.length} 句` + (hiddenSamples ? `，其中 ${hiddenSamples} 句用于学习` : '');
        $('#removeOutside').hidden = s.scope === 'one';
        const pending = approval && !s.outsideApproval;
        const msg = duplicate ? '该姓名已存在，请选择已有人物。'
            : !n ? '请选择要标记的发言。' : !name ? '请选择或新建人物。'
            : (groups > 1 ? `跨 ${groups} 个声音组 · ` : '') + `${n} 句 → ${name}` + (s.lock ? ' · 锁定' : ' · 不锁定');
        const summary = $('#commitInfo');
        summary.textContent = summary.title = msg;
        summary.classList.toggle('warn', !!duplicate || mixedNames || groups > 1 || !!pending);
        const submit = $('#assignApply');
        submit.textContent = busy ? (learn.length ? '正在保存标记和声纹…' : '正在保存标记…')
            : n ? `确认标记 ${n} 句` : '确认标记';
        submit.disabled = !n || !name || !!duplicate || !!pending || busy;
    }

    function apply() {
        const s = panel;
        if (s.docId !== doc.id || s.source !== lines) {
            dismiss();
            return toast('转写已变化，请重新选择发言。');
        }
        const { chosen, learn, name, duplicate, approval } = plan();
        if (!chosen.length || !name || duplicate) return;
        if (approval && approval !== s.outsideApproval) {
            refreshPicks();
            return toast('请先核对筛选外的发言。');
        }
        const scope = s.scope === 'manual' && chosen.length === 1 ? 'one' : s.scope;
        const seed = chosen.includes(s.i) ? s.i : chosen[0];
        write('assign', {
            seed: lines[seed].uid, scope,
            ids: chosen.map(i => lines[i].uid),
            learnIds: learn.map(i => lines[i].uid),
            personId: s.creating ? null : s.target,
            newName: s.creating ? name : null,
            locked: s.lock
        });
    }

    function switchScope(scope, picks) {
        const s = panel;
        if (hearing?.key === 'picked') endAudition();
        if (picks) s.picks = new Set(picks);
        if (scope === s.scope && !picks) return;
        s.scope = scope;
        s.page = 0;
        s.reviewPicks = false;
        s.unlock = false;
        s.outsideApproval = null;
        drawAssignment();
    }

    async function hear(button) {
        const s = panel, item = button.dataset.single;
        const key = button.dataset.hear || 'row' + item;
        try {
            if (hearing?.key === key) return endAudition();
            if (s.kind === 'book') {
                const selected = item === undefined ? s.filtered : [s.samples[+item]];
                await auditionSamples(selected.map(x => x.id), key);
            } else {
                const selected = item !== undefined ? [+item] : key === 'group' ? s.original : key === 'one' ? [s.i] : plan().chosen;
                const valid = selected.filter(canPlay);
                if (!valid.length) return toast('所选发言没有可靠的时间戳。');
                await audition(valid, key);
            }
        } catch (error) {
            report(error);
        }
    }

    function auditionUI(force = false) {
        const s = panel;
        if (!s) return;
        const key = hearing?.key, i = hearing?.i;
        if (!force && s.heard === i && s.heardKey === key) return;
        s.heardKey = key;
        s.heard = i;
        for (const el of side.querySelectorAll('[data-line]')) {
            const index = +el.dataset.line;
            const active = !!hearing && (s.kind === 'book' ? s.samples[index].id === i : index === i);
            el.classList.toggle('hearing', active);
            if (active) {
                const box = el.closest('#pickList') || body;
                const a = el.getBoundingClientRect(), b = box.getBoundingClientRect();
                if (a.top < b.top || a.bottom > b.bottom) box.scrollTop += a.top - b.top - 8;
            }
        }
        for (const btn of side.querySelectorAll('[data-single],[data-hear]')) {
            const single = btn.dataset.single;
            const active = !!hearing && (btn.dataset.hear || 'row' + single) === key;
            btn.classList.toggle('listening', active);
            if (!btn.dataset.initial) btn.dataset.initial = btn.innerHTML;
            const name = single === undefined ? '结束试听' : s.kind === 'book' ? '结束' : stamp(+single);
            btn.innerHTML = active ? icon('pause') + name : btn.dataset.initial;
            btn.title = active ? '结束试听，回到原位置' : btn.disabled ? '没有可试听的片段' : single === undefined ? btn.textContent : '试听此片段';
            btn.setAttribute('aria-pressed', String(active));
        }
    }

    async function openBook(filter = '', page = 0) {
        if (busy || !doc) return;
        show('声纹样本', {kind: 'book', filter, samples: [], filtered: []});
        const s = panel;
        body.innerHTML = '<p class="intro" role="status">正在读取本场声纹样本…</p>';
        foot.innerHTML = '<div class="panelBtns"><button class="outlined" id="doneBook">完成</button></div>';
        markVisibleRows();
        try {
            const { samples } = await request('samples', {});
            if (s !== panel || s.docId !== doc?.id) return;
            s.page = page;
            s.samples = samples;
            sampleCounts.set(lines, samples.length);
            identityUI();
            drawBook();
        } catch (error) {
            if (s !== panel) return;
            body.innerHTML = '<p class="intro">暂时无法读取样本。</p><button class="outlined" id="retryBook">重试</button>';
            report(error);
        }
    }

    function sampleRow(sample) {
        const s = panel, i = s.index.get(sample);
        const duration = (sample.durationMs / 1000).toFixed(1) + ' 秒';
        const deleting = s.removing === sample;
        const confirm = deleting ? `<div class="removeWarning" role="alert">
            <p>确定删除「${esc(sample.name)}」的这份本机声音副本吗？本场原录音会保留。删除可能影响后续识别，无法撤销。${doc.canUndo ? '上一次人物归属也将无法撤销。' : ''}</p>
            <div class="panelBtns"><button class="outlined" id="cancelRemoveSample">取消</button>
            <button id="confirmRemoveSample">确认删除样本</button></div></div>` : '';
        return `<div class="bookRow ${color(s.owners.get(sample.personId).index)}" data-line="${i}">
            <div class="sampleLine"><i class="dot"></i><b title="${esc(sample.name)}">${esc(sample.name)}</b>
            <button class="listenPick" data-single="${i}" aria-label="试听第 ${i+1} 份样本">${icon('play')}试听</button>
            <span>${duration}</span>${sample.paused ? '<span class="pauseTag">已暂停</span>' : ''}
            ${doc.readOnly ? '' : `<button class="textbtn deleteSample" title="移除本机声音副本" data-remove="${i}">移除</button>`}</div>
            <p>${esc(sample.description)}</p>${confirm}</div>`;
    }

    function drawBook() {
        const s = panel, samples = s.samples;
        const owners = new Map();
        s.index = new Map();
        samples.forEach((x,i) => {
            s.index.set(x,i);
            if (!owners.has(x.personId)) owners.set(x.personId, {name: x.name, n: 0, index: owners.size});
            owners.get(x.personId).n++;
        });
        s.owners = owners;
        if (!owners.has(s.filter)) s.filter = '';
        s.filtered = samples.filter(x => !s.filter || x.personId === s.filter);
        if (!samples.length) {
            body.innerHTML = `<div class="empty bookEmpty">${icon('sample')}<strong>本场还没有声纹样本</strong>
                <p>确认人物归属时勾选声纹学习，通过质量检查的片段可作为本机声音样本。</p>
                ${doc.readOnly || !ids().length ? '' : '<button id="tryAssign" class="outlined">标记筛选内的发言</button>'}</div>`;
            return;
        }
        const options = [...owners].map(([id,o]) => `<option value="${esc(id)}" ${s.filter === id ? 'selected' : ''}>${esc(o.name)}（${o.n}）</option>`);
        const duration = s.filtered.reduce((sum,x) => sum + x.durationMs / 1000, 0);
        const pager = document.createElement('div');
        pager.className = 'idPager';
        const subset = pageOf(s.filtered, pager);
        body.innerHTML = `<div class="bookSummary"><strong>本场 ${samples.length} 份样本 · ${owners.size} 人</strong></div>
            <p class="intro">本机声音档案中的样本可用于后续人物识别。已暂停的样本仍可试听。</p>
            <select id="sampleOwner" aria-label="按人物筛选样本"><option value="">全部人物</option>${options.join('')}</select>
            <div class="bookCaption"><span>已选 ${s.filtered.length} 份 · ${time(duration)}</span>
            <button class="textbtn" data-hear="book">${icon('headphones')}连听样本</button></div>
            ${subset.map(sampleRow).join('')}`;
        body.append(pager);
        auditionUI(true);
    }

    function changed(e) {
        const x = e.target, s = panel;
        if (!s || busy) return;
        if (x.id === 'sampleOwner') {
            if (hearing) endAudition();
            s.filter = x.value;
            s.removing = null;
            s.page = 0;
            drawBook();
        } else if (x.id === 'targetPerson') {
            if (hearing?.key === 'picked') endAudition();
            s.target = x.value;
            x.title = x.selectedOptions[0]?.textContent || '';
            refreshPicks();
        } else if (x.id === 'confirmOutside') {
            s.outsideApproval = x.checked ? plan().approval : null;
            preview();
        } else if (x.id === 'lockPerson') {
            s.lock = x.checked;
            preview();
        } else if (x.id === 'learnVoice') {
            s.learn = x.checked;
            refreshPicks();
        } else if (x.matches('.pickCheck')) {
            pick(+x.dataset.index, x.checked);
        } else if (x.matches('.takeSample')) {
            const i = +x.dataset.index;
            if (x.checked) s.omit.delete(i);
            else s.omit.add(i);
            preview();
        }
    }

    function clicked(e) {
        const b = e.target.closest('button'), s = panel;
        if (!s || busy) return;
        if (!b) {
            if (s.scope === 'manual' && e.target.closest('.pickText')) {
                const i = +e.target.closest('.pickRow').dataset.line;
                pick(i, !s.picks.has(i));
            }
            return;
        }
        if (b.disabled) return;
        if (b.matches('[data-single],[data-hear]')) return hear(b);
        if (b.id === 'cancelAssign' || b.id === 'doneBook') return dismiss();
        if (b.dataset.turn) {
            s.page += +b.dataset.turn;
            if (s.kind === 'book') {
                s.removing = null;
                drawBook();
                body.scrollTop = 0;
            } else {
                refreshPicks();
                $('#pickList').scrollTop = 0;
            }
            return;
        }
        if (s.kind === 'book') {
            if (b.id === 'retryBook') return openBook();
            if (b.id === 'tryAssign') return openVisible(false);
            if (b.dataset.remove !== undefined) {
                if (hearing) endAudition();
                s.removing = s.samples[+b.dataset.remove];
                drawBook();
                $('#cancelRemoveSample').focus();
            } else if (b.id === 'cancelRemoveSample') {
                s.removing = null;
                drawBook();
            } else if (b.id === 'confirmRemoveSample' && s.removing) {
                write('removeSample', {id: s.removing.id});
            }
            return;
        }
        if (b.id === 'assignApply') return apply();
        if (b.id === 'allowChange') {
            s.unlock = true;
            return refreshPicks();
        }
        if (hearing?.key === 'picked') endAudition();
        if (b.id === 'useMatch' && s.scope === 'one') {
            const hint = lines[s.i]?.match;
            if (!hint || s.source !== lines || s.docId !== doc.id) return;
            s.creating = !hint.personId;
            s.target = hint.personId || '';
            s.newName = s.creating ? hint.name : '';
            s.query = '';
            s.learn = false;
            s.outsideApproval = null;
            drawAssignment();
            $(s.creating ? '#personName' : '#targetPerson').focus();
        } else if (b.id === 'newPerson') {
            s.creating = !s.creating;
            drawAssignment();
            $(s.creating ? '#personName' : '#targetPerson').focus();
        } else if (b.dataset.scope) {
            switchScope(b.dataset.scope);
        } else if (b.id === 'customize') {
            switchScope('manual', plan().chosen);
        } else if (b.id === 'removeOutside') {
            const shown = new Set(ids());
            switchScope('manual', plan().chosen.filter(i => shown.has(i)));
        } else if (b.id === 'reviewPicks') {
            s.reviewPicks = !s.reviewPicks;
            s.page = 0;
            refreshPicks();
            $('#pickList').scrollTop = 0;
        } else if (b.id === 'checkShown' || b.id === 'checkPage') {
            const shown = ids();
            const add = b.id === 'checkShown' ? shown : shown.slice(s.page * PAGE, (s.page + 1) * PAGE);
            for (const i of add) if (!blocked(i)) s.picks.add(i);
            refreshPicks();
        } else if (b.id === 'unpick') {
            s.picks.clear();
            s.page = 0;
            refreshPicks();
        }
    }

    Object.assign(window, {initIdentity, retainAssignment, identityHead, identityUI, markVisibleRows, openAssign, openBook, closeIdentity, auditionUI});

})();
