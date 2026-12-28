using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using NAudio.Wave;

namespace MeetingAudioAgent.App;

/// <summary>Offline end-to-end check of the actual transcript WebView, WPF player and local stores.</summary>
internal sealed class TranscriptReviewActionsCheck(MainWindow window, AppServices services, string folder)
{
    private sealed record Check(string Name, bool? Pass, object? Detail = null);
    private readonly List<Check> results = [];
    private WebSurface Page => window.Detail.ReviewForChecks ?? throw new InvalidOperationException("Transcript WebView unavailable.");

    // Called before services create any databases. Never reuse an existing profile, even a test copy.
    internal static bool Prepare(string root, string folder)
    {
        if (!File.Exists(Path.Combine(folder, "fixture.wav"))) return false;
        Directory.CreateDirectory(root);
        const string marker = ".unmute-test-copy";
        if (Directory.EnumerateFileSystemEntries(root).Any(entry => Path.GetFileName(entry) != marker)) return false;
        if (!File.Exists(Path.Combine(root, marker))) File.Create(Path.Combine(root, marker)).Dispose();
        // A first-run profile otherwise enables automatic processing and the normal export directory.
        new SettingsService(new AppPaths(root)).Save(new AppSettings { OutputDirectory = Path.Combine(root, "outputs") });
        return true;
    }

    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder)
    {
        var runner = new TranscriptReviewActionsCheck(window, services, folder);
        AudioPreviewPlayer.MutedForDiagnostics = true;
        try { await runner.RunAsync(); }
        catch (Exception ex)
        {
            runner.results.Add(new("runner", false, ex.ToString()));
            try { await runner.Capture("failure"); } catch { /* Preserve the original failure. */ }
        }
        var success = runner.results.All(c => c.Pass != false);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-transcript-review.json"), JsonSerializer.Serialize(new
        {
            success, version = typeof(App).Assembly.GetName().Version?.ToString(),
            fixture = File.Exists(Path.Combine(folder, "fixture.mp3"))
                ? "Three isolated recordings, WAV + MP3, muted playback"
                : "Three isolated recordings, WAV, muted playback",
            skipped = runner.results.Where(c => c.Pass is null).Select(c => c.Name),
            results = runner.results
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return success;
    }

    private Guid Seed()
    {
        if (services.IsReviewOnly || services.SettingsService.HasApiKey || services.SettingsService.HasTextApiKey
            || services.Settings.AutoGenerateMinutes || services.Settings.AutoProcessNewRecordings
            || services.Settings.OutputDirectory != Path.Combine(services.Paths.DataRoot, "outputs"))
            throw new InvalidOperationException("Transcript checks require a new, writable, offline profile.");
        var wav = Path.Combine(services.Paths.DataRoot, "review.wav");
        File.Copy(Path.Combine(folder, "fixture.wav"), wav);
        using var reader = new WaveFileReader(wav);
        if (reader.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, BitsPerSample: 16, SampleRate: 16000, Channels: 1 }
            || reader.SampleCount < 40 * 16000)
            throw new InvalidDataException("Use a synthetic mono PCM16 16 kHz WAV of at least 40 seconds.");
        var store = new SqliteRepository(services.Paths);
        using var file = File.OpenRead(wav);
        var hash = Convert.ToHexStringLower(SHA256.HashData(file));
        var recording = store.SaveRecording(new(Guid.NewGuid(), "20260108_093000_项目进度讨论.wav", hash, wav,
            "review-test", RecordingState.Completed, DurationMs: reader.SampleCount / 16));
        var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, "review-test", wav, 0, reader.SampleCount,
            16000, hash, ChunkState.Completed);
        store.SaveChunk(chunk);
        string[] text =
        [
            "我们先把今天要讨论的几个问题过一遍。", "好的，第一项是客户需求对接。",
            "每个节点的交付内容，需要项目经理跟客户一起确认。", "我来补齐对应的负责人，明天下午给大家发一版。",
            "第二项是更新状态，已完成的任务也请记录日期。", "这部分我已经核对过了，还差两条测试记录。",
            "那就一起放进本周进度表里。", "可以，周三之前我会再检查一遍。",
            "还有需要同步的风险吗？", "目前只有样件到货日期还没确认。",
            "我会和供应商确认时间。", "好的，收到消息后请更新任务列表。"
        ];
        store.SaveUtterances(text.Take((int)(reader.SampleCount / 80000)).Select((sentence, i) =>
        {
            int speaker = i % 2 + 1, start = i * 5000, end = start + 5000;
            return new Utterance(Guid.NewGuid(), recording.Id, chunk.Id, i, sentence, null, speaker.ToString(), start, end, start, end)
            { MeetingSpeakerKey = "fixture:" + speaker, MeetingSpeakerNumber = speaker };
        }).ToArray());
        return recording.Id;
    }

    // Use different source hashes, independent PCM caches and independent utterance IDs, even
    // when two recordings have exactly the same display name. Never touch the supplied files.
    private Recording SeedOther(string tag, string name, int lineCount, int trimSamples, int speakerCount = 2)
    {
        var root = services.Paths.DataRoot;
        var wav = Path.Combine(root, tag + ".wav");
        long samples;
        using (var input = new WaveFileReader(Path.Combine(root, "review.wav")))
        using (var output = new WaveFileWriter(wav, input.WaveFormat))
        {
            samples = input.SampleCount - trimSamples;
            var buffer = new byte[32768];
            for (long left = samples * input.WaveFormat.BlockAlign; left > 0;)
            {
                var n = input.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (n == 0) throw new EndOfStreamException();
                output.Write(buffer, 0, n);
                left -= n;
            }
        }
        var source = wav;
        var mp3 = Path.Combine(folder, "fixture.mp3");
        if (name.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            source = Path.Combine(root, tag + ".mp3");
            File.Copy(mp3, source);
        }
        static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        var store = new SqliteRepository(services.Paths);
        var duration = samples / 16;
        var recording = store.SaveRecording(new(Guid.NewGuid(), name, Hash(source), source, "review-test",
            RecordingState.Completed, DurationMs: duration));
        var chunk = new Chunk(Guid.NewGuid(), recording.Id, 0, "review-test", wav, 0, samples, 16000, Hash(wav), ChunkState.Completed);
        store.SaveChunk(chunk);
        store.SaveUtterances(Enumerable.Range(0, lineCount).Select(i =>
        {
            var start = i * duration / lineCount;
            var end = (i + 1) * duration / lineCount;
            var speaker = i % speakerCount + 1;
            return new Utterance(Guid.NewGuid(), recording.Id, chunk.Id, i, $"{tag} 场第 {i + 1} 句，复核交付记录。",
                null, speaker.ToString(), start, end, start, end)
            { MeetingSpeakerKey = tag + ":" + speaker, MeetingSpeakerNumber = speaker };
        }).ToArray());
        return recording;
    }

    private async Task CheckRecordingSwitches(Guid firstId)
    {
        var initial = await services.Engine.GetTranscriptAsync(firstId);
        var a = new SqliteRepository(services.Paths).GetRecording(firstId);
        var b = SeedOther("B", File.Exists(Path.Combine(folder, "fixture.mp3")) ? "原始录音.mp3" : "原始录音.wav", 120, 1600);
        var c = SeedOther("C", a.Name, initial.Utterances.Count, 3200);
        var many = SeedOther("D", "多人筛选", 184, 4800, speakerCount: 23);
        var player = window.Detail.ReviewPlaybackForChecks;
        await window.ViewModel.RefreshAsync();
        window.Navigate(AppPage.Recordings);

        async Task Open(Recording target, string stage, bool suspend = false, bool dropReceipt = false)
        {
            if (dropReceipt)
            {
                await Js("""
                    (() => {
                        const original = bridge.call;
                        bridge.call = (method,args) => {
                            if (method !== 'rendered') return original(method,args);
                            bridge.call = original;
                            return Promise.resolve();
                        };
                    })()
                    """);
            }
            if (window.Pages.SelectedIndex == (int)AppPage.Transcript)
                window.BackButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var timer = Stopwatch.StartNew();
            void Deadline()
            {
                if (timer.Elapsed.TotalSeconds > 12)
                    throw new TimeoutException($"{stage} expected {target.Id}, native={window.Detail.LibraryRecordingId}, " +
                        $"page={window.Pages.SelectedIndex}, suspended={window.Detail.ReviewForChecks?.IsSuspended}.");
            }
            if (suspend)
            {
                while (!Page.IsSuspended) { Deadline(); await Task.Delay(50); }
                await Task.Delay(450);
                results.Add(new(stage + "-suspended", Page.IsSuspended && !player.IsActive));
            }
            while (window.RecordingsWeb is not { IsShown: true }) { Deadline(); await Task.Delay(20); }
            var list = window.RecordingsWeb!;
            // Exercise the same row button, host bridge and WPF page transition as a user.
            var selector = $".rec[data-id='{target.Id}'] [data-act='transcript']";
            var click = $"(() => {{ const button = document.querySelector({JsonSerializer.Serialize(selector)}); if (!button) return false; button.click(); return true; }})()";
            while (await list.EvalAsync(click).WaitAsync(TimeSpan.FromSeconds(6)) != "true") { Deadline(); await Task.Delay(25); }
            if (dropReceipt)
            {
                while (!window.Detail.ReturnToTranscript.IsVisible)
                {
                    Deadline();
                    if (Page.ContentIsInteractive) throw new InvalidOperationException("Unconfirmed recording was interactive.");
                    await Task.Delay(40);
                }
                var firstRow = window.Detail.Sentences.Items.OfType<ViewModels.UtteranceRow>().FirstOrDefault();
                results.Add(new("receipt-timeout-shows-target", window.Detail.LibraryRecordingId == target.Id &&
                    window.Detail.DetailScroll.IsVisible && firstRow?.Model.RecordingId == target.Id));
                window.Detail.ReturnToTranscript.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            }
            // WebSurface.EvalAsync itself resumes a visible tab. Don't let the probe hide a stalled transition.
            while (window.Detail.LibraryRecordingId != target.Id || !window.Detail.TranscriptWeb.IsVisible
                || window.Detail.PresentedRevisionForChecks == 0 || window.Detail.ReviewForChecks is not { IsReady: true, IsSuspended: false })
            {
                Deadline();
                await Task.Delay(15);
            }
            while (!Page.ContentIsInteractive || window.Detail.ReviewLoading.IsVisible) { Deadline(); await Task.Delay(20); }
            results.Add(new(stage + "-interactive", true));
            var expected = await services.Engine.GetTranscriptAsync(target.Id);
            var first = expected.Utterances[0];
            await Wait($"doc?.id === '{target.Id}' && doc.revision >= {window.Detail.PresentedRevisionForChecks} && doc.title === {JsonSerializer.Serialize(target.Name)} " +
                $"&& document.querySelector('h1').textContent === doc.title && lines.length === {expected.Utterances.Count} " +
                $"&& lines[0].uid === '{first.Id}' && document.querySelector('#r0 .bodytext')?.textContent === {JsonSerializer.Serialize(first.DisplayText)}",
                stage + "-document", 8);
        }

        async Task Listen(Recording target, string stage, string button = "#play")
        {
            var observed = new List<AudioPreviewPlayer.PlaybackSample>();
            player.PlaybackSampled += observed.Add;
            try
            {
                var point = await Js($"(() => {{const b=document.querySelector({JsonSerializer.Serialize(button)}); const r=b.getBoundingClientRect();const x=r.x+r.width/2,y=r.y+r.height/2;return b.contains(document.elementFromPoint(x,y)) ? [x,y] : null}})()");
                var xy = JsonSerializer.Deserialize<double[]>(point) ?? throw new InvalidOperationException($"{stage} playback button obstructed");
                await Page.ClickPointerAsync(xy[0], xy[1]);
                await Wait("playing()", seconds: 5);
                var clock = Stopwatch.StartNew();
                while (!observed.Any(p => p.Stage == "progress" && p.PositionMs > observed[0].PositionMs + 150))
                {
                    if (clock.Elapsed.TotalSeconds > 10)
                        throw new TimeoutException($"{stage} no audio progress for {target.Id}. Player={player.Error}; page=" +
                            await Js("({id:doc?.id,revision:doc?.revision,pos,live,message:document.querySelector('#toast').textContent})"));
                    await Task.Delay(35);
                }
                await Wait("playing() && pos > .1 && !document.querySelector('#toast').textContent.includes('转写已更新')", seconds: 5);
                await Click("#play");
                await Wait("!playing()");
                var paths = observed.Select(p => p.TrackPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                results.Add(new(stage + "-audio", paths.Length == 1 && string.Equals(paths[0], target.SnapshotPath, StringComparison.OrdinalIgnoreCase),
                    new { expected = target.SnapshotPath, actual = paths, firstMs = observed[0].PositionMs, lastMs = observed[^1].PositionMs }));
            }
            finally { player.PlaybackSampled -= observed.Add; }
        }

        await Open(a, "library-a");
        await Listen(a, "library-a", "#r2 .stamp");
        await Click("#speakerToggle");
        await Click("#people [data-person='0']");
        await Input("#search", "今天");
        await Click("#r0 .edit");
        const string draft = "仅属于第一场的未保存草稿";
        await Input("#r0 textarea", draft);
        await Click("#r0 .person");
        await Wait("pos >= 10 && selected.size === 1 && q && drafts[0] && !document.querySelector('#identity').hidden", "a-active-state");
        await Js("window.__staleDocument = structuredClone(doc); true");
        var stale = await Js("({recordingId:doc.id,revision:doc.revision,uid:lines[0].uid,original:lines[0].t,text:'过期写入'})");

        await Open(b, "a-to-b", suspend: true);
        const string clean = "pos === 0 && !playing() && !selected.size && !q && !document.querySelector('#search').value && " +
            "editing < 0 && !Object.keys(drafts).length && document.querySelector('#identity').hidden && !document.querySelector('#lines textarea')";
        await Wait(clean, "b-isolated-controls");
        await Capture("second-meeting");
        await Listen(b, "a-to-b");
        await Js("receiveDocument(window.__staleDocument); true");
        await Wait($"doc.id === '{b.Id}' && lines.length === 120 && document.querySelector('h1').textContent === doc.title", "ignore-delayed-a-document");
        var near39 = (await services.Engine.GetTranscriptAsync(b.Id)).Utterances.Where(l => l.StartMs.HasValue).MinBy(l => Math.Abs(l.StartMs!.Value - 39000))!;
        // Offscreen sentences retain the anchor. Timestamp controls appear only
        // after scrolling them into the viewport, then receive a real pointer click.
        await Js($"document.querySelector('#r{near39.Index}').scrollIntoView({{block:'center',behavior:'instant'}}); true");
        await Wait($"document.querySelector('#r{near39.Index} .stamp')", "b-time-controls-appear");
        await Listen(b, "b-timestamp", $"#r{near39.Index} .stamp");
        await Wait($"pos >= {near39.StartMs} / 1000 && pos < {near39.StartMs} / 1000 + 3", "b-correct-offset");
        await Js("document.querySelector('#r1').scrollIntoView({block:'center',behavior:'instant'}); true");
        await Wait("document.querySelector('#r1 .edit')", "b-edit-controls-reappear");
        await Js($"window.__oldEdit = null; bridge.call('edit', {stale}).then(() => window.__oldEdit = 'accepted', e => window.__oldEdit = e.message);");
        await Wait("window.__oldEdit !== null && window.__oldEdit !== undefined");
        results.Add(new("reject-stale-a-edit", await Js("window.__oldEdit.includes('更新')") == "true", await Js("window.__oldEdit")));
        await Click("#r1 .edit");
        const string saved = "第二场的修订只应写入第二场。";
        await Input("#r1 textarea", saved);
        await Click("#r1 .save");
        await Wait($"!writing && editing < 0 && lines[1].t === '{saved}'");
        var afterA = await services.Engine.GetTranscriptAsync(a.Id);
        var afterB = await services.Engine.GetTranscriptAsync(b.Id);
        results.Add(new("b-edits-only-b", afterB.Utterances[1].EditedText == saved && afterB.Utterances.Count(l => l.EditedText != null) == 1
            && afterA.Utterances.Select(l => (l.Id, l.DisplayText)).SequenceEqual(initial.Utterances.Select(l => (l.Id, l.DisplayText)))));

        await Open(a, "b-to-a", suspend: true);
        await Wait($"pos >= 10 && !playing() && document.querySelector('#r0 textarea')?.value === '{draft}'", "a-position-draft-restored");
        await Click("#r0 .cancel");
        await Wait("!writing && editing < 0");
        // Hold an accepted draft reply across a second visit to the same ID.
        await Js("""
            (() => {
                const original=bridge.call;
                bridge.call=(m,a)=>{
                    bridge.call=original;
                    return original(m,a).then(value => new Promise(resolve => window.releaseReply=()=>resolve(value)));
                };
                request('draft',{uid:lines[1].uid,text:null,original:lines[1].t})
                    .then(()=>window.oldReply="accepted", error=>window.oldReply=error.name);
            })()
            """);
        await Wait("!!window.releaseReply");
        var previousRevision = await Js("doc.revision");
        await Open(a, "reenter-a", suspend: true);
        await Wait($"doc.revision > {previousRevision}", "reenter-a-fresh-revision");
        await Js("window.releaseReply()");
        await Wait("window.oldReply==='AbortError'", "reenter-reject-late-reply");
        await Js($"window.__oldEdit = null; bridge.call('edit', {stale}).then(() => window.__oldEdit = 'accepted', e => window.__oldEdit = e.message);");
        await Wait("window.__oldEdit !== null && window.__oldEdit !== undefined");
        results.Add(new("reject-old-revision-of-same-meeting", await Js("window.__oldEdit.includes('更新')") == "true"
            && (await services.Engine.GetTranscriptAsync(firstId)).Utterances[0].EditedText is null));
        await Listen(a, "reenter-a");
        await Open(c, "same-name-c");
        await Wait(clean, "same-name-c-controls");
        await Listen(c, "same-name-c");
        await Open(a, "rapid-return-a");
        await Listen(a, "rapid-return-a");
        await Open(c, "timeout-c", dropReceipt: true);
        await Listen(c, "timeout-c");
        await Open(many, "many");
        await Click("#speakerToggle");
        await Wait("!$('#speakerDropdown').hidden && $$('#people button').length===23 && $('#people').scrollWidth <= $('#people').clientWidth", "speaker-dropdown-23");
        await Input("#speakerQuery", "23");
        await Wait("$$('#people button').length===1 && $('#people button').innerText.includes('23')", "speaker-search");
        await Click("#people button");
        await Wait("selected.size===1 && filterView && filterListen && ids().length===8 && queue().length===8", "speaker-single-view-listen");
        await Click("#speakerToggle");
        await Click("#speakerMulti");
        await Click("#people button[aria-pressed=false]");
        await Wait("selected.size===1 && queue().length===8", "speaker-multi-draft");
        await Click("#speakerApply");
        await Wait("selected.size===2 && ids().length===16 && queue().length===16", "speaker-multi-apply");
        await Toggle("#onlyView", false);
        await Input("#search", "复核");
        await Wait("ids().length===184 && queue().length===16 && queue().every(allowed)", "search-respects-listen-filter");
        await Click("#clear");
        await Click("#batch");
        await Click("#checkPage");
        await Wait("$$('.pickCheck:checked').length===80", "batch-one-page");
        await Click("#checkShown");
        await Wait("panel?.kind==='assign' && panel.picks.size===184", "batch-all-pages");
        await Js("document.querySelector('#r6').scrollIntoView({block:'center',behavior:'instant'}); true");
        await Wait("document.querySelector('#r6 .markSpeaker')", "batch-manual-controls-visible");
        await Click("#r6 .markSpeaker");
        await Click("[data-scope='manual']");
        await Wait("panel.picks.size===1 && panel.picks.has(6) && !panel.learn", "new-anchor-resets-batch");
        await Click("#identityClose");
        await Open(a, "after-timeout-a");
        await Input("#seek", "0", "input");
        await Input("#seek", "0", "change");
        await Wait("!playing() && pos < .05 && !Object.keys(drafts).length", "reset-before-playback-suite");
    }

    private async Task RunAsync()
    {
        var id = Seed();
        async Task<Utterance[]> Read() => (await services.Engine.GetTranscriptAsync(id)).Utterances.OrderBy(l => l.StartMs).ToArray();
        var initial = await Read();
        window.WindowState = System.Windows.WindowState.Normal;
        window.Left = System.Windows.SystemParameters.VirtualScreenLeft - 2400;
        window.Width = 1440;
        window.Height = 880;
        await CheckRecordingSwitches(id);
        await Wait($"doc?.id === '{id}' && lines.length === {initial.Length} && document.querySelector('#lines .line .stamp')");
        await Capture("wide");
        window.Width = window.MinWidth;
        window.Height = 700;
        window.Detail.MaxWidth = 775;
        window.Detail.MaxHeight = 560;
        await Capture("narrow");
        window.Detail.MaxWidth = window.Detail.MaxHeight = double.PositiveInfinity;
        window.Width = 1440;
        window.Height = 880;

        await CheckPlayback();
        await Input("#search", "客户");
        await Click("#playFound");
        await Wait("mode==='results' && playing() && results.length===2", "results-play");
        await Click("#play");
        await Click("#r1 .edit");
        await Input("#r1 textarea", "好，第一项是客户需求对接。");
        await Click("#r1 .save");
        await Wait("mode==='results' && results.length===2 && editing===-1 && !writing && lines[1].edited", "results-survive-edit");
        await Click("#clearSearch");
        await Input("#search", "客户需求");
        await Wait("document.querySelectorAll('#lines .line').length === 1 && document.querySelector('#lines .line').textContent.includes('客户需求')", "search");
        await Click("#clearSearch");
        await Wait("document.querySelector('#lines .line[data-id=\"0\"] .edit')");
        await Click("#lines .line[data-id='0'] .edit");
        await Wait("document.querySelector('#lines textarea')");
        const string revised = "我们先确认今天的讨论议题。";
        await Input("#lines textarea", revised);
        await Capture("edit");
        await Click("#lines .save");
        await Wait($"lines[0].t === '{revised}' && !writing && !document.querySelector('#lines textarea')");
        var edited = (await Read())[0];
        results.Add(new("text-saved", edited.EditedText == revised && edited.OriginalText == initial[0].OriginalText));

        await Click("#lines .line[data-id='0'] .markSpeaker");
        await Wait("panel?.kind==='assign' && $('#panelTitle').innerText.includes('标记说话人')", "mark-speaker-visible");
        await Click("#newPerson");
        await Input("#personName", "林悦");
        await Toggle("#lockPerson", true);
        await Wait("!document.querySelector('#learnVoice').checked", "learning-opt-in");
        await Click("[data-hear='one']");
        await Wait("playing() && hearing?.i===0 && pos > .1", "audition-line");
        await Click("[data-hear='one']");
        await Wait("!hearing && !playing() && pos>=5", "return-to-position");
        await Capture("mark");
        await Click("#assignApply");
        // A background snapshot may show the saved lock while the original
        // request is still refreshing the page. Only proceed once the user can.
        await Wait("lines[0].locked && lines[0].manual && doc.canUndo && document.querySelector('#identity').hidden && !document.querySelector('#batch').disabled", "batch-ready-after-save");
        var person = (await services.Voice.GetPersonsAsync()).Single(p => p.Name == "林悦");
        var single = await Read();
        results.Add(new("new-person-single-lock", single[0].ManualPersonId == person.Id && single[0].IsLocked
            && single.Skip(1).All(l => l.ManualPersonId is null) && (await services.Voice.GetSamplesAsync(person.Id)).Count == 0));

        await Click("#speakerReport");
        await Wait("$('#dialog').open && $('#speakerReportBody') && doc.speakerReport.groups.reduce((n,g)=>n+g.count,0)===lines.length",
            "speaker-report-partition");
        await Capture("speaker-report");
        await Click("[data-report-key='Candidate']");
        await Wait("!$('#dialog').open && participant?.has(lines[2].uid) && !participant.has(lines[0].uid) && !row(0)",
            "speaker-report-filter");
        await Click("#r2 .markSpeaker");
        await Wait("$('#useMatch') && !panel.target && !panel.learn", "speaker-match-opt-in");
        await Click("#useMatch");
        await Wait($"panel.target==='{person.Id}' && !panel.learn && panel.scope==='one' && !$('#assignApply').disabled",
            "speaker-match-single-no-learning");
        await Capture("speaker-match");
        await Click("#cancelAssign");
        results.Add(new("speaker-preview-no-write", (await Read()).Skip(1).All(l => l.ManualPersonId == null)
            && (await services.Voice.GetSamplesAsync(person.Id)).Count == 0));
        await Click("#r2 .markSpeaker");
        await Click("#useMatch");
        await Click("#assignApply");
        await Wait("lines[2].manual && !participant?.has(lines[2].uid) && !row(2) && doc.canUndo && !$('#undoAssign').disabled",
            "speaker-match-leaves-filter");
        results.Add(new("speaker-match-confirmed-only", (await Read()).Where(l => l.ManualPersonId == person.Id)
            .Select(l => l.Index).SequenceEqual([0, 2]) && (await services.Voice.GetSamplesAsync(person.Id)).Count == 0));
        await Click("#undoAssign");
        await Wait("!lines[2].manual && participant?.has(lines[2].uid) && !!row(2) && !doc.canUndo && !$('#batch').disabled",
            "speaker-match-undo-restores-filter");
        await Click("#clear");
        await Wait("!participant && !!row(0) && !panel", "speaker-report-clear");

        await Click("#batch");
        await Input("#targetPerson", person.Id.ToString(), "change");
        await Toggle("#learnVoice", false);
        await Toggle("#lockPerson", true);
        await Wait("document.querySelector('.pickCheck[data-index=\"0\"]').disabled", "batch-protects-locked");
        await Click(".pickCheck[data-index='2']");
        await Click(".pickCheck[data-index='4']");
        await Capture("batch");
        await Click("#assignApply");
        await Wait("lines[2].manual && lines[4].manual && doc.canUndo && !document.querySelector('#undoAssign').disabled");
        var batch = await Read();
        results.Add(new("batch-selected-only", batch.Where(l => l.ManualPersonId == person.Id && l.IsLocked)
            .Select(l => l.Index).SequenceEqual([0, 2, 4]) && batch.Count(l => l.ManualPersonId != null) == 3));
        await Click("#undoAssign");
        await Wait("!doc.canUndo && !lines[2].manual && !lines[4].manual && !document.querySelector('#batch').disabled");
        var restored = await Read();
        results.Add(new("undo-keeps-single-and-edit", restored.Select(l => (l.Id, l.ManualPersonId, l.IsLocked, l.DisplayText))
            .SequenceEqual(single.Select(l => (l.Id, l.ManualPersonId, l.IsLocked, l.DisplayText)))));

        await Click("#lines .line[data-id='2'] .person");
        await Input("#targetPerson", person.Id.ToString(), "change");
        var assignmentSerial = await Js("doc.revision");
        await Js("reloadDoc(); true");
        await Wait($"doc.revision > {assignmentSerial} && panel?.kind === 'assign' && document.querySelector('#targetPerson').value === '{person.Id}'", "assignment-survives-refresh");
        await Click("#scopeGroup");
        await Toggle("#learnVoice", true);
        await Wait("document.querySelector('.takeSample:checked') && !document.querySelector('#assignApply').disabled");
        await Click(".takeSample:checked");
        await Wait("document.querySelectorAll('.takeSample:checked').length===4", "select-learning-subset");
        await Capture("learn");
        await Click("#assignApply");
        await Wait("lines[2].manual && document.querySelector('#identity').hidden && !document.querySelector('#sampleBook').disabled", seconds: 90);
        var group = await Read();
        results.Add(new("same-speaker-group", group.All(l => l.RawSpeakerId == "1" ? l.ManualPersonId == person.Id : l.ManualPersonId is null)));
        var notice = JsonSerializer.Deserialize<string>(await Js("document.querySelector('#toast').textContent"));
        var voice = await services.Voice.GetStatusAsync();
        var samples = (await services.Voice.GetSamplesAsync(person.Id)).Where(s => s.RecordingId == id).ToArray();
        await Click("#more");
        await Click("#sampleBook");
        await Wait("document.querySelector('#panelBody .bookRow, #panelBody .bookEmpty')");
        await Capture("samples");
        var count = await Js("+document.querySelector('#sampleN').textContent");
        results.Add(new("sample-count", count == samples.Length.ToString(), new { count, persisted = samples.Length }));
        bool? learned = samples.Length > 0 ? samples.All(s => File.Exists(s.AudioPath))
            : !voice.Available || notice?.Contains("未学习") == true ? null : false;
        results.Add(new("voice-learning", learned, new { samples = samples.Length, voice.Available, voice.Message, notice }));
        if (samples.Length != 0)
        {
            results.Add(new("sample-subset", samples.Sum(s => s.Ranges.Count) == 4));
            await Click(".bookRow .listenPick");
            await Wait("hearing && temp?.samples && playing()", "sample-audition");
            await Task.Delay(500);
            await Wait("playing() && hearing");
            await Click(".bookRow .listenPick");
            await Click(".deleteSample");
            await Click("#cancelRemoveSample");
            results.Add(new("sample-cancel-preserves-file", File.Exists(samples[0].AudioPath)));
            await Click(".deleteSample");
            await Click("#confirmRemoveSample");
            await Wait("!doc.canUndo && document.querySelector('#sampleN').textContent==='0' && document.querySelector('.bookEmpty')", "remove-sample");
            var remaining = await services.Voice.GetSamplesAsync(person.Id);
            results.Add(new("sample-removal-retains-assignment", !remaining.Any(s => s.RecordingId == id) &&
                (await Read()).Count(l => l.ManualPersonId == person.Id) == group.Count(l => l.ManualPersonId == person.Id)));
        }
        await Click("#identityClose");
        await Click("#r3 .fav");
        await Click("#stars");
        await Wait("ids().length===1 && ids()[0]===3", "star-filter");
        await Click("#clear");
        await Wait("!starred && $('#filterOptions').hidden && !$('#batch').disabled");
        await Click("#more");
        var beforeMenuRefresh = await Js("doc.revision");
        await Js("void reloadDoc().catch(report)");
        await Wait($"doc.revision>{beforeMenuRefresh} && !$('#pop').hidden && $('#pop button:last-child')?.textContent.includes('原文工具')",
            "same-meeting-refresh-keeps-more");
        await Click("#pop button:last-child");
        await Task.Delay(500);
        if (!window.Detail.ReturnToTranscript.IsVisible) throw new InvalidOperationException("Missing transcript return button.");
        window.Detail.ReturnToTranscript.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Task.Delay(500);
        await Wait("document.querySelector('#r3 .fav.active') && !playing() && !hearing && lines[0].edited", "return-from-classic");
        results.Add(new("webview-resumed", window.Detail.TranscriptWeb.IsVisible));
        await Click("#r3 .extra");
        await Click("#pop [data-act='2']");
        await Wait("playing() && temp?.type==='loop' && pos>18.5 && pos<20", "sentence-loop-start");
        await Wait("playing() && pos>=15 && pos<18", "sentence-loops");
        await Click("#noticeBtn");
        await Wait("!playing() && !temp", "loop-return");
    }

    private async Task CheckActualRateAfterDrag(string speed, int target)
    {
        await Click("#speed");
        await Click($"[data-speed='{speed}']");
        await Wait($"speed === {speed} && playing()");
        await Task.Delay(400);
        var coords = JsonSerializer.Deserialize<double[]>(await Js($$"""
            (() => {
                const rail = document.querySelector('#seek'), r = rail.getBoundingClientRect();
                const x = t => r.left + .5 + (r.width - 1) * t / rail.max;
                window.trustedDrag = false;
                rail.addEventListener('pointerdown', e => window.trustedDrag = e.isTrusted, {once: true});
                return [x(+rail.value), x({{target}}), r.top + r.height / 2];
            })()
            """))!;
        await Page.DragPointerAsync(coords[0], coords[1], coords[2]);
        await Wait($"trustedDrag && !dragging && held === null && playing() && pos > {target} + .2 && pos < {target} + 4");
        // WPF may report the selected SpeedRatio while advancing at exactly 1x.
        // Measure continuous playback, excluding the seek and the initial buffer.
        await Task.Delay(550);
        var player = window.Detail.ReviewPlaybackForChecks;
        // Timestamp the actual media samples so UI dispatch jitter at either
        // endpoint cannot be mistaken for a rate change.
        var samples = new List<(long Stamp, long Pos)>();
        void Observe(AudioPreviewPlayer.PlaybackSample sample)
        {
            if (sample.Stage == "progress") samples.Add((Stopwatch.GetTimestamp(), sample.PositionMs));
        }
        player.PlaybackSampled += Observe;
        try { await Task.Delay(1500); }
        finally { player.PlaybackSampled -= Observe; }
        if (samples.Count < 10 || Stopwatch.GetElapsedTime(samples[0].Stamp, samples[^1].Stamp).TotalSeconds < 1.1)
            throw new InvalidOperationException("Insufficient continuous playback after the drag.");
        var start = samples[0].Pos;
        var end = samples[^1].Pos;
        var elapsedMs = Stopwatch.GetElapsedTime(samples[0].Stamp, samples[^1].Stamp).TotalMilliseconds;
        var effective = (end - start) / elapsedMs;
        var expected = double.Parse(speed, System.Globalization.CultureInfo.InvariantCulture);
        var label = await Js("document.querySelector('#speed').textContent");
        results.Add(new($"drag-effective-{speed}x", Math.Abs(effective - expected) < .25 &&
            await Js($"playing() && speed === {speed} && parseFloat(document.querySelector('#speed').textContent) === speed") == "true",
            new { label, start, end, elapsedMs, effective,
                points = samples.Where((_, i) => i % 5 == 0).Select(s => new { ms = (int)Stopwatch.GetElapsedTime(samples[0].Stamp, s.Stamp).TotalMilliseconds, s.Pos }) }));
    }

    private async Task CheckPlayback()
    {
        await Click("#play");
        await Wait("playing() && pos > .22", "play-advances");
        await Click("#speed");
        await Click("[data-speed='2']");
        await Wait("speed === 2 && playing()", "speed-2x");
        await CheckActualRateAfterDrag("3", 24);
        await CheckActualRateAfterDrag("2.5", 6);
        await Click("#speed");
        await Click("[data-speed='2']");
        await Input("#volume", "0.4");
        await Wait("vol === .4 && +document.querySelector('#volume').value === .4", "volume");
        await Js("""
            (() => {
                const rail = document.querySelector('#seek');
                rail.dispatchEvent(new PointerEvent('pointerdown', {bubbles:true}));
                rail.value = '16';
                rail.dispatchEvent(new Event('input', {bubbles:true}));
                rail.dispatchEvent(new Event('change', {bubbles:true}));
                rail.dispatchEvent(new PointerEvent('pointerup', {bubbles:true}));
            })()
            """);
        await Wait("playing() && pos > 16.2 && pos < 20", "drag-resumes");
        await Click("#play");
        await Wait("!playing()", "pause");
        await Click("#lines .line[data-id='1'] .bodytext");
        await Wait("playing() && pos >= 5 && pos < 9", "sentence-jump");
        await Task.Delay(550);
        var before = window.Detail.ReviewPlaybackForChecks.PositionMs;
        var timer = Stopwatch.StartNew();
        await Task.Delay(1100);
        var actual = (window.Detail.ReviewPlaybackForChecks.PositionMs - before) / timer.Elapsed.TotalMilliseconds;
        results.Add(new("sentence-effective-2x", Math.Abs(actual - 2) < .24, new { actual }));
        await Wait("playing() && pos > 10.1 && pos < 14 && document.querySelector('#r2.current')", "continues-into-next-speaker");
        await Click("#play");
        await Wait("!playing()");
        await Click("#speakerToggle");
        await Click("#people [data-person='0']");
        await Toggle("#onlyListen", true);
        await Wait("!document.querySelector('#filterOptions').hidden && document.querySelector('#onlyListen').checked");
        await Click("#lines .line[data-id='0'] .stamp");
        await Wait("playing() && pos > .1 && pos < 4");
        // Inspect the first position after the opening sentence. A filtered jump must land in
        // the third sentence, without playing the intervening five seconds of speaker 2.
        var clock = Stopwatch.StartNew();
        await Wait("playing() && pos > 5.1");
        var landed = await Js("pos");
        results.Add(new("only-listen-skips-other-speaker", await Js("pos >= 10 && pos < 14") == "true",
            new { landed, elapsedMs = clock.ElapsedMilliseconds }));
        await Click("#play");
        await Wait("!playing()");
        await Capture("filtered");
        await Click("#clear");
        await Wait("document.querySelector('#filterOptions').hidden");
    }

    private Task<string> Js(string script) => Page.EvalAsync(script).WaitAsync(TimeSpan.FromSeconds(8));

    private async Task Wait(string expression, string? name = null, int seconds = 15)
    {
        var clock = Stopwatch.StartNew();
        while (await Js($"Boolean({expression})") != "true")
        {
            if (clock.Elapsed.TotalSeconds >= seconds)
            {
                var state = $"Native={window.Detail.LibraryRecordingId} Visible={window.Detail.TranscriptWeb.IsVisible} Window={window.WindowState} Suspended={Page.IsSuspended} " +
                    await Js("({id:doc?.id,title:doc?.title,count:lines.length,first:lines[0]?.t,run,pos,live,started,ended,mode,revision:doc?.revision,filter:[...selected],editing,message:document.querySelector('#toast').textContent})");
                throw new TimeoutException($"{expression} after {seconds}s. Page: {state}");
            }
            await Task.Delay(80);
        }
        if (name is not null) results.Add(new(name, true));
    }

    private async Task Control(string selector, string script)
    {
        var ok = await Js("(() => { const e = document.querySelector(" + JsonSerializer.Serialize(selector)
            + "); if (!e || e.disabled || e.hidden) return false; " + script + "; return true; })()");
        if (ok != "true") throw new InvalidOperationException("Unavailable control: " + selector);
    }

    private Task Click(string selector) => Control(selector, "e.click()");
    private Task Toggle(string selector, bool value) => Control(selector, $"if (e.checked !== {JsonSerializer.Serialize(value)}) e.click()");
    private Task Input(string selector, string value, string change = "input") =>
        Control(selector, $"e.value={JsonSerializer.Serialize(value)}; e.dispatchEvent(new Event('{change}', {{ bubbles:true }}))");

    private async Task Capture(string name)
    {
        window.UpdateLayout();
        await Task.Delay(350);
        var path = Path.Combine(folder, $"transcript-{name}.png");
        var viewport = await Js("[innerWidth,innerHeight,document.documentElement.scrollWidth]");
        var before = File.GetLastWriteTimeUtc(path);
        await Page.CaptureAsync(path);
        results.Add(new("screenshot-" + name, File.Exists(path) && File.GetLastWriteTimeUtc(path) > before
            && new FileInfo(path).Length > 1024, new { viewport }));
    }
}
