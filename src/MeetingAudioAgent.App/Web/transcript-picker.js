'use strict';

// The picker edits a draft during multi-select. Only applying it changes playback.
function initSpeakerPicker() {
    const root = $('#speakerPicker'), toggle = $('#speakerToggle'), popup = $('#speakerDropdown');
    const query = $('#speakerQuery'), choices = $('#people'), multi = $('#speakerMulti');
    let draft = new Set(), multiple = false, rows = [], source;
    const compact = s => s.toLowerCase().replace(/\s/g, '');
    function close(restoreFocus = false) {
        if (popup.hidden) return;
        popup.hidden = true;
        toggle.setAttribute('aria-expanded','false');
        if (restoreFocus) toggle.focus({preventScroll:true});
    }
    function pick(next) {
        close(true);
        unfilter();
        selected = next;
        filterView = filterListen = true;
        onFilter();
    }
    function draw() {
        const term = compact(query.value);
        multi.setAttribute('aria-pressed', String(multiple));
        multi.textContent = multiple ? '单选' : '多选';
        multi.title = multiple ? '退出多选，切回单选' : '同时选择多位说话人';
        $('#speakerActions').hidden = !multiple;
        $('#speakerApply').textContent = draft.size ? '应用（' + draft.size + ' 人）' : '显示全部';
        $('#speakerAll').setAttribute('aria-pressed', String(!draft.size && !participant));
        $('#speakerAll').innerHTML = icon('users') + '<span>全部说话人</span><small>' + rows.length + ' 人</small>';
        const matches = rows.filter(r => compact(r.label).includes(term));
        const scroll = choices.scrollTop;
        choices.innerHTML = matches.map(({p, count, label}) => {
            const on = draft.has(p);
            return '<button data-person="' + p + '" class="p' + (p%6) + '" aria-pressed="' + on +
                '" title="' + escape(label) + '"><i class="dot"></i><span>' + escape(label) +
                '</span><small>' + count + ' 句</small><i class="choiceMark ' + (multiple ? 'many' : '') +
                '">' + (on ? icon('check') : '') + '</i></button>';
        }).join('') || '<div class="noSpeaker">没有匹配的说话人</div>';
        choices.scrollTop = scroll;
    }
    function open() {
        if (!doc) return;
        closeMenu();
        query.value = '';
        multiple = selected.size > 1;
        draft = new Set(selected);
        popup.hidden = false;
        toggle.setAttribute('aria-expanded','true');
        draw();
        const top = popup.getBoundingClientRect().top;
        popup.style.maxHeight = Math.max(100, innerHeight - top - 12) + 'px';
        choices.scrollTop = 0;
        choices.querySelector('[aria-pressed="true"]')?.scrollIntoView({block:'nearest'});
        query.focus({preventScroll:true});
    }
    function update(counts) {
        if (source !== lines) {
            close();
            source = lines;
            const used = new Map();
            names.forEach(s => used.set(s, (used.get(s)||0)+1));
            rows = people.filter(p => counts[p]).map(p => ({
                p, count: counts[p],
                label: names[p] + (used.get(names[p]) > 1 ? '（第 ' + (p+1) + ' 组）' : '')
            })).sort((a,b) => b.count-a.count || a.p-b.p);
        }
        const labels = rows.filter(r => selected.has(r.p)).map(r => r.label);
        const allLabel = '全部说话人（' + rows.length + '）';
        const title = participant ? doc.participant?.label || '所选人物' :
            labels.length > 1 ? labels[0] + ' 等 ' + labels.length + ' 人' : labels[0] || allLabel;
        $('#speakerLabel').textContent = title;
        toggle.title = '筛选说话人 · ' + (labels.join('、') || title);
        toggle.disabled = rows.length === 0;
        toggle.classList.toggle('filtered', !!participant || labels.length > 0);
    }
    toggle.onclick = () => popup.hidden ? open() : close(true);
    multi.onclick = () => {
        multiple = !multiple;
        if (!multiple) draft = new Set(selected);
        draw();
        query.focus();
    };
    query.oninput = () => { choices.scrollTop = 0; draw(); };
    choices.onclick = e => {
        const button = e.target.closest('[data-person]');
        if (!button) return;
        const p = +button.dataset.person;
        if (!multiple) { pick(new Set([p])); return; }
        if (draft.has(p)) draft.delete(p); else draft.add(p);
        draw();
        choices.querySelector('[data-person="' + p + '"]')?.focus({preventScroll:true});
    };
    $('#speakerAll').onclick = () => pick(new Set());
    $('#speakerApply').onclick = () => pick(new Set(draft));
    $('#speakerReset').onclick = () => { draft.clear(); draw(); };
    $('#speakerCancel').onclick = () => close(true);
    root.addEventListener('keydown', e => {
        if (popup.hidden || e.isComposing) return;
        e.stopPropagation();
        const opts = [$('#speakerAll'), ...choices.querySelectorAll('button')];
        const index = opts.indexOf(e.target);
        if (e.key === 'Escape') close(true);
        else if (e.key === 'Enter' && e.target === query) opts[1]?.click();
        else if (e.key === 'ArrowDown') opts[Math.min(opts.length-1, index < 0 && query.value ? 1 : index+1)].focus();
        else if (e.key === 'ArrowUp') (index <= 0 ? query : opts[index-1]).focus();
        else return;
        e.preventDefault();
    });
    document.addEventListener('pointerdown', e => { if (!root.contains(e.target)) close(); });
    document.addEventListener('focusin', e => { if (!root.contains(e.target)) close(); });
    window.addEventListener('resize', () => close());
    return {update,close};
}
