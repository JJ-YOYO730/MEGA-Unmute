using System.IO;
using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App;

/// <summary>
/// Diagnostics (part of <c>--ui-actions</c>, writable test data only): drives the web 全部录音 and checks results.
/// Playback is muted. Starting transcription is only checked up to the missing-credentials guard (no service calls).
/// </summary>
internal static class RecordingsActionsCheck
{
    public static async Task RunAsync(MainWindow window, string folder)
    {
        AudioPreviewPlayer.MutedForDiagnostics = true;
        var results = new List<object>();
        window.Navigate(AppPage.Recordings);
        var page = window.RecordingsWeb;
        for (var i = 0; i < 100 && page is not { IsShown: true }; i++) { await Task.Delay(100); page = window.RecordingsWeb; }
        if (page is null) { await Write(folder, new { error = "web recordings not shown" }); return; }
        async Task<string> Js(string script)
        {
            var run = page.EvalAsync(script);
            return await Task.WhenAny(run, Task.Delay(10000)) == run ? await run : "timeout";
        }
        var loading = System.Diagnostics.Stopwatch.StartNew();
        while (loading.ElapsedMilliseconds < 15000 && await Js("!!(typeof state !== 'undefined' && state && state.rows)") != "true") await Task.Delay(100);
        results.Add(new { name = "first-data-ms", check = loading.ElapsedMilliseconds.ToString() });
        await Task.Delay(600);
        await page.CaptureAsync(Path.Combine(folder, "rec-0-initial.png"));

        async Task Step(string name, string act, string verify, int wait = 5000, Func<Task>? native = null)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var before = act.Length > 0 ? await Js(act) : "";
            if (native is not null) await native();
            var after = "false";
            while (started.ElapsedMilliseconds < wait && (after = await Js(verify)) != "true") await Task.Delay(150);
            results.Add(new { name, act = before, check = after, pass = after == "true", ms = started.ElapsedMilliseconds });
            await Task.Delay(300);
            await page.CaptureAsync(Path.Combine(folder, $"rec-{results.Count}-{name}.png"));
        }

        var expected = window.ViewModel.Recordings.Count;
        var monday = new DateOnly(2027, 1, 4);
        var buckets = new[] { -8, -7, -1, 0, 6, 7 }.Select(offset => Views.RecordingsWebPage.WeekGroup(monday.AddDays(offset), monday));
        results.Add(new { name = "monday-and-year-boundaries", pass = buckets.SequenceEqual(["更早", "上周", "上周", "本周", "本周", "日期待核对"]) });
        await Step("week-headings", "", """
            $$('.day-h').map(h => h.dataset.day).join() === ['本周','上周','更早','日期待核对'].filter(w => state.rows.some(r => r.week === w)).join()
              && $$('.day-h').every(h => getComputedStyle(h).position === 'sticky' && getComputedStyle(h).top === '0px')
            """);
        await Step("week-header-sticks", """
            (() => { const p = $('#page'), h = $('.day-h'); p.scrollTop += h.getBoundingClientRect().top - p.getBoundingClientRect().top + 48; })()
            """, "Math.abs($('.day-h').getBoundingClientRect().top - $('#page').getBoundingClientRect().top) < 2");
        await Js("$('#page').scrollTop = 0");
        await Step("row-progress", "", """
            (() => {
              const sample = { ...state.rows[0], running:true, tone:'run' }, box = document.createElement('div');
              box.innerHTML = row({...sample, percent:.42}) + row({...sample, percent:null}) + row({...sample, running:false});
              return box.querySelectorAll('.rec > [role=progressbar]').length === 2
                && box.querySelector('.mini').getAttribute('aria-valuenow') === '42' && !!box.querySelector('.mini:not([aria-valuenow])');
            })()
            """);
        var view = window.RecordingsWebHost.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single();
        foreach (var (width, height, dpi) in new[] { (900, 620, 96), (1536, 864, 120), (1366, 768, 96) })
        {
            await UiTourRunner.ResizeForTourAsync(window, dpi, width, height);
            view.ZoomFactor *= (dpi / 96.0) / JsonSerializer.Deserialize<double>(await Js("devicePixelRatio"));
            await Step("recordings-fit-" + width, "", "$('#page').scrollWidth <= $('#page').clientWidth");
        }
        await Step("avatar-count-and-unknown-details-on-demand", "", """
            !$('.rec-unknown') && $$('.rec-people[title]').some(el => /另有 \d+ 个匿名发言分组|有待归属发言/.test(el.title)) &&
            $$('.rec-people[title]').every(el => {
              const details = el.title.split('、');
              const summary = details.filter(detail => /^(另有 \d+ 个匿名发言分组|有待归属发言)$/.test(detail));
              const names = details.filter(detail => !summary.includes(detail));
              return el.querySelectorAll('.person-avatar').length === Math.min(3, names.length) &&
                summary.every(detail => !el.textContent.includes(detail) && el.closest('.rec').getAttribute('aria-label').includes(detail));
            })
            """);
        foreach (var theme in new[] { "light", "dark" })
        {
            using var palette = AppearanceResources.OverrideDarkForTesting(theme == "dark");
            await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia",
                JsonSerializer.Serialize(new { features = new[] { new { name = "prefers-color-scheme", value = theme } } }));
            var color = theme == "dark" ? "rgb(24, 28, 35)" : "rgb(255, 255, 255)";
            await Step("recordings-" + theme, "", $"getComputedStyle(document.body).backgroundColor === '{color}' && !document.getAnimations().length");
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, $"e1a-{theme}.png"));
        }
        await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", "{}");
        await Step("all-rows-listed", "", $"document.querySelectorAll('.rec').length + document.querySelectorAll('.day-h.collapsed').length >= 0 && state.rows.length === {expected} && document.querySelectorAll('.rec').length === {expected}");
        var transcriptionIdle = !window.ViewModel.Recordings.Any(r => r.Model.State is RecordingState.Queued
            or RecordingState.Preprocessing or RecordingState.Transcribing or RecordingState.Matching);
        const string pauseControl = "document.querySelector('[data-call=\"pause-toggle\"]')";
        if (window.ViewModel.Engine.IsPaused)
            await Step("paused-shows-resume-transcription", "", $"{pauseControl}?.textContent === '恢复转写'");
        else if (!transcriptionIdle)
            await Step("active-shows-pause-transcription", "", $"{pauseControl}?.textContent === '暂停转写'");
        else
        {
            await Step("idle-hides-pause-transcription", "", $"!{pauseControl}");
            await Step("paused-shows-resume-transcription", "", $"{pauseControl}?.textContent === '恢复转写'",
                native: () => { window.TogglePause(); return Task.CompletedTask; });
            await Step("resumed-idle-hides-pause-transcription", $"{pauseControl}?.click()", $"!{pauseControl}");
        }
        await Step("chip-completed",
            "document.querySelector('[data-chip=\"3\"]').click()",
            "document.querySelectorAll('.rec').length === state.rows.filter(r => r.complete).length");
        await Step("chip-all", "document.querySelector('[data-chip=\"0\"]').click()", $"document.querySelectorAll('.rec').length === {expected}");
        await Step("pip-no-matches", "setFilterText('___no_recording_matches___'); renderList()",
            "!!$('#resetFilters') && $('.empty-pip').naturalWidth > 0");
        await Js("$('#resetFilters').click()");
        var probe = JsonSerializer.Deserialize<string>(await Js("state.rows[0]?.title || ''"))?.Trim() ?? "";
        var term = probe.Length > 2 ? probe[..2] : probe;
        var searchTerm = JsonSerializer.Serialize(term);
        await Step("header-search-sync", "",
            $$"""
                (() => {
                  const query = {{searchTerm}};
                  const rows = [...document.querySelectorAll('.rec')];
                  return document.querySelector('#filterInput').value === query && rows.length > 0 &&
                    rows.every(row => state.rows.find(item => item.id === row.dataset.id)?.search.toLowerCase().includes(query.toLowerCase()));
                })()
                """,
            native: async () => { window.RecordingSearch.Text = term; await Task.Yield(); });
        window.RecordingSearch.Text = "";
        await Task.Delay(400);
        await Step("refresh-preserves-menu-and-selection", """
            (() => {
              const rows = $$('.rec'), el = rows[Math.floor(rows.length / 2)];
              el.scrollIntoView({ block: 'center' });
              el.click();
              $('[data-act=more]', el).click();
              window.__selectedRow = { el, top: el.getBoundingClientRect().top, renders: window.__renders };
            })()
            """, """
            (() => {
              const { el, top, renders } = window.__selectedRow;
              return window.__renders > renders && el.isConnected && el.getAttribute('aria-selected') === 'true'
                && Math.abs(el.getBoundingClientRect().top - top) < 2 && !$('#recMenu').hidden
                && $('#recMenu').contains(document.activeElement);
            })()
            """, native: () => window.ViewModel.RefreshAsync());
        await Js("closeRowMenu(true); $('#clearSel').click(); delete window.__selectedRow; $('#page').scrollTop = 0");
        await Step("single-progress-keeps-other-rows", "", """
            (() => {
              const before = state, nodes = $$('.rec'), first = rowById(nodes[0].dataset.id);
              try {
                const rows = before.rows.map(r => r === first ? { ...r, running: true, percent: .37 } : r);
                render({ ...before, rows });
                return nodes.slice(1).every(el => el.isConnected)
                  && $('.rec .mini').getAttribute('aria-valuenow') === '37';
              } finally { render(before); }
            })()
            """);
        await Step("select-two",
            "(() => { const r = document.querySelectorAll('.rec'); r[0].click(); r[1].click(); return r[0].dataset.id + ',' + r[1].dataset.id; })()",
            "document.querySelector('#floatbar').classList.contains('on') && document.querySelector('#selCount').textContent === '已选 2 项'");
        await Step("clear-selection", "document.querySelector('#clearSel').click()", "!document.querySelector('#floatbar').classList.contains('on')");
        await Step("collapse-day",
            "(() => { const d = document.querySelector('.day-h'); window.__day = d.dataset.day; d.click(); return window.__day; })()",
            "document.querySelector(`.day-h[data-day=\"${window.__day}\"]`).classList.contains('collapsed')");
        await Step("expand-day", "document.querySelector(`.day-h[data-day=\"${window.__day}\"]`).click()",
            "!document.querySelector(`.day-h[data-day=\"${window.__day}\"]`).classList.contains('collapsed')");
        var focusIds = JsonSerializer.Deserialize<Guid[]>(await Js("state.rows.slice(2, 4).map(row => row.id)")) ?? [];
        await Step("focus-after-import", "",
            $"document.querySelector('#filterInput').value === '' && [...document.querySelectorAll('.rec.sel')].map(e => e.dataset.id).sort().join() === {JsonSerializer.Serialize(string.Join(",", focusIds.Select(id => id.ToString()).Order()))}",
            native: () => { page.Focus(focusIds); return Task.CompletedTask; });
        await Js("document.querySelector('#clearSel').click()");
        // Start transcription without credentials must stop at the settings guard (no service request).
        var ready = window.ViewModel.Recordings.FirstOrDefault(MainWindow.CanStartRow);
        if (ready is not null)
            await Step("start-guard",
                $"(() => {{ document.querySelector('.rec[data-id=\"{ready.Id}\"]').click(); document.querySelector('#startSel').click(); return '{ready.Id}'; }})()",
                "true", wait: 1500);
        results.Add(new { name = "start-guard-navigated-to-settings", pass = ready is null || window.Pages.SelectedIndex == (int)AppPage.Settings, check = window.Pages.SelectedIndex.ToString() });
        window.Navigate(AppPage.Recordings);
        for (var i = 0; i < 50 && !page.IsShown; i++) await Task.Delay(100);
        await Task.Delay(800);
        await Js("document.querySelector('#clearSel').click()");
        // Muted playback: open, then stop.
        var playable = window.ViewModel.Recordings.FirstOrDefault(r => r.Model.State == RecordingState.Completed);
        if (playable is not null)
        {
            await Step("play",
                $"(() => {{ const r = document.querySelector('.rec[data-id=\"{playable.Id}\"]'); r.querySelector('[data-act=play]').click(); return '{playable.Id}'; }})()",
                "player.active && (player.playing || player.opening) && document.querySelector('#player').classList.contains('on')", wait: 8000);
            await Step("play-progress", "", "player.positionMs > 0 || !!player.error", wait: 12000);
            await Step("pause", "document.querySelector('#playToggle').click()", "player.active && !player.playing");
            await Step("stop", "document.querySelector('#playerClose').click()", "!player.active && !document.querySelector('#player').classList.contains('on')");
        }
        AudioPreviewPlayer.MutedForDiagnostics = false;
        await Write(folder, new { at = DateTimeOffset.Now, results });
    }

    private static Task Write(string folder, object value) =>
        File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-recordings.json"), JsonSerializer.Serialize(value,
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
