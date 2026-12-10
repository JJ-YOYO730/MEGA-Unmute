using System.IO;
using System.Text.Json;
using MeetingAudioAgent.App.Presentation;

namespace MeetingAudioAgent.App;

/// <summary>
/// Diagnostics (<c>--ui-actions &lt;folder&gt;</c>, writable test data only): drives the web 我的跟进 like a user
/// and checks each result in the state pushed back by the app.
/// </summary>
internal static class FollowUpActionsCheck
{
    public static async Task RunAsync(MainWindow window, string folder)
    {
        Directory.CreateDirectory(folder);
        var results = new List<object>();
        window.Navigate(AppPage.Assistant);
        var page = window.FollowUpsWeb;
        for (var i = 0; i < 100 && page is not { IsShown: true }; i++) { await Task.Delay(100); page = window.FollowUpsWeb; }
        if (page is null) { await Write(folder, new { error = "web follow-ups not shown" }); return; }
        async Task<string> Js(string script) => await page.EvalAsync(script);
        async Task Step(string name, string act, string verify, int wait = 6000)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            if (act == "undo")
            {
                while (!window.StatusUndo.IsVisible && started.ElapsedMilliseconds < 2500) await Task.Delay(50);
                if (window.StatusUndo.IsVisible)
                    window.StatusUndo.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            }
            var before = act == "undo" ? act : await Js(act);
            var after = "false";
            while (started.ElapsedMilliseconds < wait && (after = await Js(verify)) != "true") await Task.Delay(150);
            results.Add(new { name, act = before, check = after, pass = after == "true", ms = started.ElapsedMilliseconds });
            await Task.Delay(400);
            await page.CaptureAsync(Path.Combine(folder, $"step-{results.Count}-{name}.png"));
        }

        var loading = System.Diagnostics.Stopwatch.StartNew();
        while (loading.ElapsedMilliseconds < 20000 && await Js("!!(window.state || (typeof state !== 'undefined' && state))") != "true") await Task.Delay(100);
        results.Add(new { name = "first-data-ms", check = loading.ElapsedMilliseconds.ToString() });
        // Wait for the background full analysis to replace the instantly shown stored list.
        while (loading.ElapsedMilliseconds < 30000 && await Js("(window.__renders || 0) >= 2") != "true") await Task.Delay(150);
        results.Add(new { name = "full-analysis-ms", check = loading.ElapsedMilliseconds.ToString() });
        await Task.Delay(800);
        await page.CaptureAsync(Path.Combine(folder, "step-0-initial.png"));
        var view = window.FollowUpsWebHost.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single();
        await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
        foreach (var theme in new[] { "light", "dark" })
        {
            using var palette = AppearanceResources.OverrideDarkForTesting(theme == "dark");
            await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia",
                JsonSerializer.Serialize(new { features = new[] { new { name = "prefers-color-scheme", value = theme } } }));
            await Step("followups-" + theme, """
                renderLists({...state, groups: {...state.groups, open: state.groups.suggested.slice(0,5).map((task,i) => {
                  const label = ['逾期 11月19日','今天 17:00','周日 17:00','11月28日'][i], key = deadlineGroups[i][0];
                  return {...task, state:'open', direction:'promised', proposal:null, review:[], due:label ? {label,tone:key} : null, deadlineGroup:key};
                })}})
                """, $"matchMedia('(prefers-color-scheme: {theme})').matches && $$('#lists [data-group]').map(e=>e.dataset.group).join() === 'late,today,week,later,none'");
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, $"e1b-{theme}.png"));
        }
        await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", "{}");

        // 1. Confirm the first suggestion (keeps its proposed deadline).
        await Step("accept-suggestion",
            "(() => { $('[data-filter=review]').click(); const task = state.groups.suggested.find(t => t.direction !== 'waiting'); window.__id = task.id; $(`.fu[data-id=\"${CSS.escape(task.id)}\"] [data-op=accept]`).click(); $('[data-filter=promised]').click(); })()",
            "state.groups.open.some(t => t.id === window.__id)", 8000);
        // 2. Postpone it to tomorrow through the date menu.
        await Step("postpone-tomorrow",
            "(() => { $(`.fu[data-id=\"${CSS.escape(window.__id)}\"] [data-postpone]`).click(); $('#customDate').click(); window.__quick = !$('#customTime').hidden && !$('#dateMenu [data-when=monday]').hidden && $('#dateMenu [data-when=eod]').hidden; $('#dateMenu [data-when=tomorrow]').click(); })()",
            "window.__quick && state.groups.open.find(t => t.id === window.__id)?.due?.label.startsWith('明天') === true");
        // 3. Complete it, then 4. undo from the toast.
        await Step("complete",
            "(() => { document.querySelector(`.fu[data-id=\"${CSS.escape(window.__id)}\"] [data-op=complete]`).click(); return window.__id; })()",
            "state.groups.history.some(t => t.id === window.__id && t.historyState === 'completed')");
        await Step("undo-complete",
            "undo",
            "state.groups.open.some(t => t.id === window.__id)");
        // 5. Dismiss another suggestion, then 6. undo.
        await Step("dismiss-suggestion",
            "(() => { $('[data-filter=review]').click(); const r = document.querySelector('.fu [data-op=dismiss]').closest('.fu'); window.__sid = r.dataset.id; r.querySelector('[data-op=dismiss]').click(); return window.__sid; })()",
            "state.groups.history.some(t => t.id === window.__sid && t.historyState === 'dismissed')");
        await Step("undo-dismiss",
            "undo",
            "state.groups.suggested.some(t => t.id === window.__sid)");
        // 7. Archive via the more menu and restore from history.
        await Step("archive",
            "(() => { $('[data-filter=promised]').click(); document.querySelector(`.fu[data-id=\"${CSS.escape(window.__id)}\"] [data-more]`).click(); document.querySelector('#moreMenu [data-m=archive]').click(); return window.__id; })()",
            "state.groups.history.some(t => t.id === window.__id && t.historyState === 'archived')");
        await Step("restore-from-history",
            "(() => { document.querySelector('.group details').open = true; document.querySelector(`.fu[data-id=\"${CSS.escape(window.__id)}\"] [data-op=restore]`).click(); return window.__id; })()",
            "state.groups.open.some(t => t.id === window.__id)");
        // 8. Evidence side sheet opens with at least one quote.
        await Step("evidence-sheet",
            "(() => { document.querySelector(`.fu[data-id=\"${CSS.escape(window.__id)}\"] [data-evidence]`).click(); return 'open'; })()",
            "document.querySelector('#sheet').classList.contains('on') && document.querySelectorAll('#sheetBody .quote').length > 0", 900);
        await Js("$('#sheetClose').click()");

        await Write(folder, new { at = DateTimeOffset.Now, results });
    }

    private static Task Write(string folder, object value) =>
        File.WriteAllTextAsync(Path.Combine(folder, "ui-actions.json"), JsonSerializer.Serialize(value,
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
}
