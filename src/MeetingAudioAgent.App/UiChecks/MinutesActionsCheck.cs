using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

/// <summary>Drives real WebView2 controls against the writable offline fixture.</summary>
internal sealed class MinutesActionsCheck(MainWindow window, AppServices services, string folder)
{
    private const string MenuIdle = "document.querySelector('#minutes-scroll').getAttribute('aria-busy') !== 'true'";
    private readonly List<Check> _checks = [];
    private readonly Dictionary<(Guid Meeting, string Identity), string> _speakerLabels = [];
    private MinutesWebPage Page => window.MinutesWeb ?? throw new InvalidOperationException("Web minutes were not created.");
    private MeetingDetail Detail => window.Minutes.ReaderDetail ?? throw new InvalidOperationException("No meeting is loaded.");
    private sealed record Check(string Name, bool Pass, object? Detail = null);
    private sealed record QuoteProbe(Guid Meeting, string Kind, int Index, MeetingLine Line, MeetingLine? Before, MeetingLine? After);
    private sealed record RealExcerptFixture(Guid UtteranceId, string WavePath);

    public static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder)
    {
        Directory.CreateDirectory(folder);
        var check = new MinutesActionsCheck(window, services, folder);
        try { await check.RunAsync(); }
        catch (Exception error) { check._checks.Add(new("runner", false, error.ToString())); }
        var success = check._checks.Count > 0 && check._checks.All(result => result.Pass);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-minutes.json"), JsonSerializer.Serialize(new
        {
            success, version = typeof(App).Assembly.GetName().Version?.ToString(),
            audio = "muted", api = "offline clients", results = check._checks
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return success;
    }

    private async Task RunAsync()
    {
        var available = window.ViewModel.Recordings.Where(row => row.Meeting?.HasMinutes == true).ToArray();
        var longest = available.OrderByDescending(row => row.Meeting!.DurationMs ?? row.Model.DurationMs).First();
        var latest = available.OrderByDescending(row => row.Meeting!.StartUtc).First();
        var previousMute = AudioPreviewPlayer.MutedForDiagnostics;
        AudioPreviewPlayer.MutedForDiagnostics = true;
        window.WindowState = WindowState.Normal;
        window.Width = 1320;
        window.Height = 880;
        try
        {
            await WaitAsync(() => Task.FromResult(window.TodayWeb?.IsShown == true), "overview-ready");
            var longestMs = await OpenAsync(longest.Id);
            Record("microphone-filter-editable-after-transcription", await IsTrueAsync(
                "!document.querySelector('#mic-filter').hidden && !document.querySelector('#mic-enabled').disabled && !document.querySelector('#mic-status').textContent.includes('只读')"));
            Record("longest-first-screen", longestMs <= 1500, new
            {
                ms = longestMs, meetingId = longest.Id, durationMs = Detail.Meeting.DurationMs,
                lines = Detail.Source.Lines.Count, starts = "OpenMeetingAsync", ends = "WebView2 double requestAnimationFrame",
                firstOpenStages = _firstOpenStages
            });
            var scroll = await ScrollAsync();
            Record("longest-scroll", scroll["bottom"]?.GetValue<bool>() == true && scroll["horizontalOverflow"]?.GetValue<bool>() == false, scroll);
            await CaptureAsync("minutes-long");
            await JsAsync("document.querySelector('#minutes-scroll').scrollTop = 0");

            var longestDecision = FindDecision(Detail);
            await CheckQuoteAsync(longestDecision);
            await CheckLongPresentationAsync();
            await CaptureAsync("minutes-evidence");
            await CheckPlaybackAsync(longestDecision);
            await ClickAsync("#minutes-jump");
            await WaitAsync(() => Task.FromResult(window.Pages.SelectedIndex == (int)AppPage.Transcript
                && window.Detail.Sentences.SelectedItem is UtteranceRow selected
                && selected.Model.Id == longestDecision.Line.UtteranceId && selected.Model.RecordingId == longest.Id), "jump-selects-exact-utterance");
            await WaitAsync(() => Task.FromResult(Page.IsSuspended), "minutes-suspended-when-hidden");

            var latestMs = await OpenAsync(latest.Id);
            Record("latest-first-screen", window.Minutes.MeetingId == latest.Id && window.MinutesFirstPaint?.Meeting == latest.Id,
                new { ms = latestMs, meetingId = latest.Id, lines = Detail.Source.Lines.Count });
            await CaptureAsync("minutes-body");
            var latestDecision = FindDecision(Detail);
            await CheckReaderStyleAsync(latestDecision);
            await CheckQuoteAsync(latestDecision);
            await CheckRealExcerptAsync(latestDecision);
            await EscapeDrawerAsync();

            var owner = await Task.Run(() => FindOwnerAsync(available));
            await OpenAsync(owner.Meeting);
            await CheckQuoteAsync(owner);
            await EscapeDrawerAsync();
            await CheckQuoteAsync(FindCommitment(Detail));
            await EscapeDrawerAsync();
            await CheckMissingQuoteAsync(available);

            await OpenAsync(latest.Id);
            await CheckMenusAsync();
            await CheckNoClassicSwitchAsync();
            await CheckFeedbackAsync();
        }
        finally
        {
            AudioPreviewPlayer.MutedForDiagnostics = previousMute;
            window.Minutes.DiagnosticCopy = window.Minutes.DiagnosticOpenPath = null;
        }
    }

    private object? _firstOpenStages;
    private async Task<double> OpenAsync(Guid id)
    {
        var opened = Stopwatch.GetTimestamp();
        await window.OpenMeetingAsync(id);
        await WaitAsync(() => Task.FromResult(Page.IsShown && window.MinutesFirstPaint?.Meeting == id), "painted-minutes");
        await WaitAsync(async () => await IsTrueAsync("!document.querySelector('#minutes-document').hidden"), "minutes-body-visible");
        _firstOpenStages ??= new
        {
            browserReadyMs = Math.Round(Stopwatch.GetElapsedTime(opened, window.MinutesBrowserReadyAt).TotalMilliseconds, 1),
            detailReadyMs = Math.Round(Stopwatch.GetElapsedTime(opened, window.MinutesDetailReadyAt).TotalMilliseconds, 1)
        };
        return Math.Round(Stopwatch.GetElapsedTime(opened, Math.Max(opened, window.MinutesFirstPaint!.Value.Timestamp)).TotalMilliseconds, 1);
    }

    private static QuoteProbe FindDecision(MeetingDetail detail)
    {
        var version = detail.CurrentVersion!;
        var displayed = ApprovedMinutesTemplate.ParseData(version.Artifact.DataJson);
        var decisions = displayed["decisions"]!.AsArray();
        for (var index = 0; index < decisions.Count; index++)
        {
            var text = decisions[index]?["outcome"]?.GetValue<string>();
            var evidence = version.Artifact.Auxiliary.DecisionEvidence?.SingleOrDefault(row => row.Text == text);
            var expected = evidence?.LineIds.Select(reference => detail.Source.Lines.FirstOrDefault(line => line.Id == reference))
                .FirstOrDefault(line => line is { RecognitionWarning: null, ReliableTiming: true } && line.EndMs - line.StartMs >= 800);
            if (expected is not null && evidence!.LineIds[0] == expected.Id) return Probe(detail, "decision", index, expected);
        }
        throw new InvalidOperationException("The snapshot has no timed decision with a primary source reference.");
    }

    private async Task<QuoteProbe> FindOwnerAsync(IReadOnlyList<RecordingRow> rows)
    {
        foreach (var row in rows.OrderByDescending(item => item.Meeting!.StartUtc))
        {
            var detail = await services.Meetings.GetMeetingAsync(row.Id);
            if (detail.CurrentVersion is not { } version || version.Artifact.Auxiliary.ActionEvidence is not { Count: > 0 }) continue;
            var data = ApprovedMinutesTemplate.ParseData(version.Artifact.DataJson);
            var displayed = data["actions"]!.AsArray();
            for (var index = 0; index < displayed.Count; index++)
            {
                if (displayed[index] is not JsonObject action || action["owner"]?.GetValue<string>() is not { Length: > 0 } owner
                    || MinutesSourceEvidence.MatchAction(version, action) is not { Assignment: "assigned", LineIds: [var reference] }) continue;
                var name = owner.Split(['(', '（'], 2)[0].Trim();
                var line = detail.Source.Lines.SingleOrDefault(line => line.Id == reference);
                if (line is not { RecognitionWarning: null, Identity: "Manual" } || line.Speaker != name) continue;
                return Probe(detail, "owner", index, line);
            }
        }
        throw new InvalidOperationException("The snapshot has no named owner with direct source evidence.");
    }

    private static QuoteProbe FindCommitment(MeetingDetail detail)
    {
        var artifact = detail.CurrentVersion!.Artifact;
        var data = ApprovedMinutesTemplate.ParseData(artifact.DataJson);
        var items = data["topics"]!.AsArray().SelectMany(topic => topic!["groups"]!.AsArray())
            .SelectMany(group => group!["items"]!.AsArray()).Where(item => item?["label"]?.GetValue<string>() == "承诺").ToArray();
        for (var index = 0; index < items.Length; index++)
        {
            var text = items[index]!["text"]!.GetValue<string>();
            var proof = artifact.Auxiliary.Highlights.SingleOrDefault(point => point.Text == text);
            if (proof?.LineIds is not [var reference]) continue;
            var line = detail.Source.Lines.SingleOrDefault(line => line.Id == reference);
            if (line is { RecognitionWarning: null }) return Probe(detail, "commitment", index, line);
        }
        throw new InvalidOperationException("The owner meeting has no commitment with one saved source reference.");
    }

    private static QuoteProbe Probe(MeetingDetail detail, string kind, int index, MeetingLine line)
    {
        var position = detail.Source.Lines.TakeWhile(item => item.Id != line.Id).Count();
        return new(detail.Meeting.Id, kind, index, line, position > 0 ? detail.Source.Lines[position - 1] : null,
            position + 1 < detail.Source.Lines.Count ? detail.Source.Lines[position + 1] : null);
    }

    private async Task CheckQuoteAsync(QuoteProbe probe)
    {
        var selector = $"[data-evidence='{probe.Kind}'][data-index='{probe.Index}']";
        await WaitAsync(() => IsTrueAsync($"!!document.querySelector({JsonSerializer.Serialize(selector)})"), probe.Kind + "-evidence-available");
        await ClickAsync(selector);
        await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-evidence').dataset.evidenceState === 'found'"), probe.Kind + "-quote-found");
        var evidence = JsonNode.Parse(await JsAsync("""
            (() => {
                const drawer = document.querySelector('#minutes-evidence');
                const extract = id => {
                    const node = document.querySelector(id);
                    return node.hidden ? null : {text: node.querySelector('.txt').textContent,
                        speaker: node.querySelector('.minutes-speaker').textContent, time: node.querySelector('.ts').textContent};
                };
                return {line: drawer.dataset.lineId, original: extract('#minutes-evidence-original'),
                    before: extract('#minutes-evidence-before'), after: extract('#minutes-evidence-after')};
            })()
            """))!;
        bool Matches(JsonNode? actual, MeetingLine? expected) => expected is null ? actual is null
            : actual?["text"]?.GetValue<string>() == expected.Text
                && MatchesSpeaker(probe.Meeting, expected, actual?["speaker"]?.GetValue<string>())
                && actual?["time"]?.GetValue<string>() == (expected.ReliableTiming && expected.StartMs is { } offset
                    ? MainViewModel.FormatTime(offset) : "时间未确认");
        Record(probe.Kind + "-exact-text-and-context", evidence["line"]?.GetValue<string>() == probe.Line.UtteranceId.ToString("N")
            && Matches(evidence["original"], probe.Line) && Matches(evidence["before"], probe.Before) && Matches(evidence["after"], probe.After),
            new { meetingId = probe.Meeting, lineId = probe.Line.Id, probe.Line.StartMs, probe.Line.EndMs, before = probe.Before?.Id, after = probe.After?.Id });
    }

    private bool MatchesSpeaker(Guid meeting, MeetingLine line, string? label)
    {
        if (line.Identity == "Manual" && !string.IsNullOrWhiteSpace(line.Speaker)) return line.Speaker == label;
        if (label is null || !Regex.IsMatch(label, @"^说话人 [1-9][0-9]*$")) return false;
        var identity = (meeting, line.SpeakerIdentity ?? line.Speaker);
        return _speakerLabels.TryAdd(identity, label) || _speakerLabels[identity] == label;
    }

    private async Task CheckLongPresentationAsync()
    {
        var quotes = ApprovedMinutesTemplate.ParseData(Detail.CurrentVersion!.Artifact.DataJson)["quotes"]!.AsArray();
        var stats = JsonNode.Parse(await JsAsync("""
            (() => {
                const excerpts = document.querySelector('#minutes-quotes');
                const titles = [...excerpts.querySelectorAll('.minutes-excerpt-group > h3')].map(title => title.textContent);
                const samples = [...excerpts.querySelectorAll('.minutes-quotation')];
                const original = document.querySelector('#minutes-evidence-original .txt').textContent;
                const speaker = document.querySelector('#minutes-evidence-original .minutes-speaker').textContent;
                const matches = samples.filter(sample => sample.firstElementChild.textContent === original);
                return {quotes: samples.length, uniqueTitles: titles.length === new Set(titles).size,
                    panelMatchesExcerpt: matches.length > 0 && matches.every(sample =>
                        sample.querySelector('.minutes-speaker')?.textContent === speaker),
                    genericLeadRemoved: !document.querySelector('.minutes-brief')?.textContent.includes('本次讨论涉及相关讨论')};
            })()
            """))!;
        Record("excerpt-groups-shared-speaker-and-overview", stats["quotes"]!.GetValue<int>() == quotes.Count
            && stats["uniqueTitles"]!.GetValue<bool>() && stats["panelMatchesExcerpt"]!.GetValue<bool>()
            && stats["genericLeadRemoved"]!.GetValue<bool>(), stats);
    }

    private async Task CheckReaderStyleAsync(QuoteProbe probe)
    {
        var layout = JsonNode.Parse(await JsAsync("""
            (() => {
                const section = document.querySelector('#minutes-document .minutes-section');
                const card = document.querySelector('#minutes-document').getBoundingClientRect();
                const text = section.getBoundingClientRect();
                const title = document.querySelector('#minutes-title').getBoundingClientRect();
                const toolbar = document.querySelector('.minutes-toolbar').getBoundingClientRect();
                return {width: text.width, cardWidth: card.width, devicePixelRatio, titleOffset: title.x - text.x,
                    toolbarOffset: toolbar.x - text.x,
                    usesSharedFont: getComputedStyle(section).fontFamily === getComputedStyle(document.body).fontFamily};
            })()
            """))!;
        Record("reading-width-alignment-font", layout["cardWidth"]!.GetValue<double>() <= 601
            && Math.Abs(layout["titleOffset"]!.GetValue<double>()) <= 1
            && Math.Abs(layout["toolbarOffset"]!.GetValue<double>()) <= 1
            && layout["usesSharedFont"]!.GetValue<bool>(), layout);
        var selector = JsonSerializer.Serialize($"[data-evidence='{probe.Kind}'][data-index='{probe.Index}']");
        await Page.MovePointerAsync(1, 1);
        var resting = JsonNode.Parse(await JsAsync($$"""
            (() => {
                const row = document.querySelector({{selector}});
                row.scrollIntoView({block: 'nearest'});
                const style = getComputedStyle(row);
                const icon = getComputedStyle(row.querySelector('.minutes-evidence-icon'));
                return {decoration: style.textDecorationLine, background: style.backgroundColor,
                    iconHidden: icon.visibility === 'hidden' || Number(icon.opacity) === 0};
            })()
            """))!;
        Record("evidence-row-default", resting["decoration"]!.GetValue<string>() == "none" && resting["iconHidden"]!.GetValue<bool>());
        await JsAsync($$"""
            (() => {
                const row = document.querySelector({{selector}});
                const toggle = 'details > summary:first-of-type';
                const previous = [...document.querySelectorAll('button, input, select, textarea, a[href], ' + toggle + ', [tabindex]')].filter(node => {
                    const summary = node.matches(toggle);
                    const collapsed = node.closest('details:not([open])');
                    return !node.disabled && (node.tabIndex >= 0 || summary && !node.hasAttribute('tabindex'))
                        && (!collapsed || summary && node.parentElement === collapsed) && node.getClientRects().length
                        && (row.compareDocumentPosition(node) & Node.DOCUMENT_POSITION_PRECEDING);
                }).at(-1);
                previous?.focus({preventScroll: true});
            })()
            """);
        await Page.PressTabAsync();
        var focus = JsonNode.Parse(await JsAsync($$"""
            (() => {
                const row = document.querySelector({{selector}});
                const outline = getComputedStyle(row);
                const result = {focused: document.activeElement === row, visible: row.matches(':focus-visible'),
                    style: outline.outlineStyle, width: parseFloat(outline.outlineWidth), documentActive: document.hasFocus()};
                row.blur();
                return result;
            })()
            """))!;
        Record("evidence-row-keyboard-focus", focus["focused"]!.GetValue<bool>() && focus["visible"]!.GetValue<bool>()
            && focus["style"]!.GetValue<string>() == "solid" && focus["width"]!.GetValue<double>() > 0, focus);
        await WaitForHoverAsync(selector, $$"""
            (() => {
                const row = document.querySelector({{selector}});
                const style = getComputedStyle(row);
                const icon = getComputedStyle(row.querySelector('.minutes-evidence-icon'));
                return row.matches(':hover') && style.cursor === 'pointer' && getComputedStyle(row.querySelector('.minutes-anchor-text')).textDecorationLine === 'underline'
                    && icon.visibility === 'visible' && Number(icon.opacity) > 0.9;
            })()
            """, "evidence-row-hover");
        await CaptureAsync("minutes-hover");
        await Page.MovePointerAsync(1, 1);
    }

    private async Task CheckPlaybackAsync(QuoteProbe probe)
    {
        await ClickAsync("#minutes-play");
        await WaitAsync(async () => window.MinutesPlaybackPosition > probe.Line.StartMs
            && await IsTrueAsync("document.querySelector('#minutes-evidence').dataset.playbackState === 'playing'"), "muted-playback");
        Record("excerpt-playback-range", AudioPreviewPlayer.MutedForDiagnostics && window.MinutesPlaybackEnd == probe.Line.EndMs
            && window.MinutesPlaybackPosition < probe.Line.EndMs,
            new { positionMs = window.MinutesPlaybackPosition, endMs = window.MinutesPlaybackEnd });
        await ClickAsync("#minutes-play");
        await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-evidence').dataset.playbackState === 'stopped'"), "stop-excerpt");
    }

    private async Task CheckRealExcerptAsync(QuoteProbe probe)
    {
        var fixtureFile = Path.Combine(services.Paths.DataRoot, "fixture-media", "real-excerpt.json");
        if (!File.Exists(fixtureFile)) return;
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var fixture = JsonSerializer.Deserialize<RealExcerptFixture>(await File.ReadAllTextAsync(fixtureFile), json);
        if (fixture is null || fixture.UtteranceId != probe.Line.UtteranceId || !Path.IsPathFullyQualified(fixture.WavePath))
            throw new InvalidOperationException("The real excerpt fixture does not identify the latest decision's source.");

        var player = window.MinutesPlayerForDiagnostics;
        var trace = new List<(AudioPreviewPlayer.PlaybackSample Sample, long Timestamp)>();
        void Collect(AudioPreviewPlayer.PlaybackSample sample) => trace.Add((sample, Stopwatch.GetTimestamp()));
        player.PlaybackSampled += Collect;
        try
        {
            await ClickAsync("#minutes-play");
            await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-evidence').dataset.playbackState === 'playing'"), "real-excerpt-playing");
            await WaitAsync(async () => trace.Any(point => point.Sample.Stage == "end")
                && await IsTrueAsync("document.querySelector('#minutes-evidence').dataset.playbackState === 'stopped'"), "real-excerpt-auto-stops");
        }
        finally { player.PlaybackSampled -= Collect; }

        var start = trace.Single(point => point.Sample.Stage == "start");
        var end = trace.Single(point => point.Sample.Stage == "end");
        var progress = trace.Where(point => point.Sample.Stage == "progress").Select(point => point.Sample.PositionMs)
            .Where(position => position > start.Sample.PositionMs && position < end.Sample.PositionMs).Distinct().ToArray();
        const int toleranceMs = 150;
        var sourceMatched = trace.All(point => string.Equals(point.Sample.TrackPath, fixture.WavePath, StringComparison.OrdinalIgnoreCase));
        var pass = sourceMatched && progress.Length > 2 && progress.SequenceEqual(progress.Order())
            && Math.Abs(start.Sample.PositionMs - probe.Line.StartMs!.Value) <= toleranceMs
            && Math.Abs(progress[0] - probe.Line.StartMs.Value) <= toleranceMs
            && Math.Abs(end.Sample.PositionMs - probe.Line.EndMs!.Value) <= toleranceMs;
        var result = new
        {
            pass, sourceMatched, muted = AudioPreviewPlayer.MutedForDiagnostics, toleranceMs,
            expectedStartMs = probe.Line.StartMs, expectedEndMs = probe.Line.EndMs,
            actualStartMs = start.Sample.PositionMs, actualEndMs = end.Sample.PositionMs,
            progressSamples = progress.Length, firstProgressMs = progress.FirstOrDefault(), lastProgressMs = progress.LastOrDefault(),
            elapsedMs = Math.Round(Stopwatch.GetElapsedTime(start.Timestamp, end.Timestamp).TotalMilliseconds, 1)
        };
        Record("real-excerpt-readonly-range", pass, result);
        await File.WriteAllTextAsync(Path.Combine(folder, "real-excerpt-playback.json"), JsonSerializer.Serialize(result, json));
    }

    private async Task CheckMissingQuoteAsync(IReadOnlyList<RecordingRow> candidates)
    {
        foreach (var row in candidates.OrderBy(item => item.Meeting!.StartUtc))
        {
            var detail = await Task.Run(() => services.Meetings.GetMeetingAsync(row.Id));
            if (detail.CurrentVersion is not { } version || version.Artifact.Auxiliary.ActionEvidence is { Count: > 0 }) continue;
            var actions = ApprovedMinutesTemplate.ParseData(version.Artifact.DataJson)["actions"]!.AsArray();
            var index = actions.ToList().FindIndex(action => action?["task"]?.GetValue<string>() is { Length: > 0 });
            if (index < 0) continue;
            await OpenAsync(row.Id);
            await WaitAsync(() => Task.FromResult(window.MinutesEvidenceReadyForDiagnostics), "legacy-evidence-projection-ready");
            await WaitAsync(() => IsTrueAsync($$"""
                (() => {
                    const row = document.querySelector(".minutes-no-evidence[data-kind='action'][data-index='{{index}}']");
                    if (!row || row.tabIndex >= 0 || row.closest('button') || row.querySelector('.minutes-evidence-icon')) return false;
                    row.click();
                    return document.querySelector('#minutes-evidence').getAttribute('aria-hidden') === 'true';
                })()
                """), "missing-quote-noninteractive");
            return;
        }
        throw new InvalidOperationException("No legacy action without a saved reference was found in the snapshot.");
    }

    private async Task CheckFeedbackAsync()
    {
        var people = await services.Voice.GetPersonsAsync();
        var self = await PersonAsync(MinutesFeedbackFixture.SelfName);
        await services.Voice.SetPersonAliasesAsync(self.Id, ["明宣", "明轩"]);
        var colleague = await PersonAsync(MinutesFeedbackFixture.ColleagueName);
        var savedPreferences = (await services.FollowUps.ReadStoredCenterAsync()).Settings;
        var apiUrl = services.Settings.TextApiBaseUrl;
        var apiModel = services.Settings.TextApiModel;
        if (services.SettingsService.HasTextApiKey) throw new InvalidOperationException("The synthetic fixture must start without an API key.");
        const string endpoint = "https://minutes-feedback.invalid/v1";

        async Task<PersonProfile> PersonAsync(string name) => people.FirstOrDefault(person => person.Name == name)
            ?? await services.Voice.CreatePersonAsync(name);

        try
        {
            await services.FollowUps.SaveSettingsAsync(savedPreferences with { SelfPersonId = self.Id, DesktopNotificationsEnabled = false });
            services.Settings.TextApiBaseUrl = endpoint;
            services.Settings.TextApiModel = "synthetic-minutes-feedback";
            services.SettingsService.SaveTextApiKey("synthetic-minutes-feedback-never-sent", endpoint);
            var meeting = MinutesFeedbackFixture.Seed(services, self, colleague);
            var start = DateTimeOffset.UtcNow;
            var capture = new Capture.CaptureStatus { IsRecording = true, Report = new(meeting, "合成录音", start, null, TimeSpan.Zero, false, null, null, null, "", 0, 0, 0, 0, 0, []) };
            foreach (var seconds in new[] { 14, 105 }) services.Pip.Mark(capture, start.AddSeconds(seconds));
            await services.Meetings.QueueMeetingAsync(meeting);
            await WaitAsync(async () =>
            {
                var detail = await services.Meetings.GetMeetingAsync(meeting);
                if (detail.Status is MinutesJobState.Failed or MinutesJobState.Uncertain)
                    throw new InvalidOperationException(detail.Meeting.Error ?? "Synthetic feedback minutes failed.");
                return detail.CurrentVersion is not null;
            }, "feedback-synthetic-minutes-generated");
            await OpenAsync(meeting);
            await WaitAsync(() => IsTrueAsync("""
                (() => {
                    const owner = document.querySelector('#minutes-my-actions #minutes-action-0 .minutes-linked-name');
                    return owner?.textContent === '顾明轩' && owner.dataset.original === '明宣' &&
                        document.querySelector('#minutes-discussion').textContent.includes('明宣传感器的接口输出保持原样');
                })()
                """), "homophone-linked-in-minutes-and-counterexample-retained");
            await WaitAsync(() => IsTrueAsync("""
                document.querySelectorAll('#minutes-discussion .minutes-topic > h3 .minutes-topic-time').length === 2 &&
                document.querySelectorAll('#minutes-side-people [data-action="participantJump"]').length === 2
                """), "discussion-and-participants-have-reliable-sources");
            var followUps = await services.FollowUps.GetCenterAsync();
            Record("homophone-owner-enters-my-follow-ups", followUps.Tasks.Any(task =>
                task.DisplayTitle == MinutesFeedbackFixture.AliasTask && task.SelfPersonId == self.Id && task.Direction == FollowUpDirection.Promised &&
                task.DisplayOwner == MinutesFeedbackFixture.SelfName && task.Evidence.Any(evidence => evidence.MeetingId == meeting)));
            var transcript = await services.Engine.GetTranscriptAsync(meeting);
            Record("homophone-original-transcript-preserved", transcript.Utterances.Any(line =>
                line.OriginalText == "明宣下周二前负责提交安装包校验清单。" && line.DisplayText == line.OriginalText));

            await CaptureReaderV3Async(meeting);
            await CheckResponsiveReaderAsync();
            await UiTourRunner.ResizeForTourAsync(window, 96, 1366, 768);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await JsAsync("document.querySelector('#minutes-scroll').scrollTop = 0");
            await WaitForHoverAsync(JsonSerializer.Serialize("#minutes-action-0 .minutes-linked-name"), """
                (() => {
                    const name = document.querySelector('#minutes-action-0 .minutes-linked-name');
                    const tooltip = document.querySelector('#minutes-name-tooltip');
                    return name.matches(':hover') && !tooltip.hidden && tooltip.textContent === '原文写法：明宣';
                })()
                """, "name-hover-shows-original-spelling");
            var hoverBounds = JsonNode.Parse(await JsAsync("""
                (() => {
                    const name = document.querySelector('#minutes-action-0 .minutes-linked-name');
                    const tip = document.querySelector('#minutes-name-tooltip span');
                    const { left, top, right, bottom } = tip.getBoundingClientRect();
                    const scope = document.querySelector('.minutes-wrap');
                    const text = document.createTreeWalker(scope, NodeFilter.SHOW_TEXT);
                    const range = document.createRange();
                    let overlaps = 0;
                    for (let node = text.nextNode(); node; node = text.nextNode()) {
                        if (!node.textContent.trim() || tip.contains(node)) continue;
                        range.selectNodeContents(node);
                        if ([...range.getClientRects()].some(r => r.left < right && r.right > left && r.top < bottom && r.bottom > top))
                            overlaps++;
                    }
                    return { top, bottom, nameBottom: name.getBoundingClientRect().bottom,
                        titleBottom: document.querySelector('#minutes-my-actions h2').getBoundingClientRect().bottom, overlaps };
                })()
                """));
            Record("name-hover-below-name-without-overlap",
                hoverBounds?["overlaps"]?.GetValue<int>() == 0
                && hoverBounds["top"]!.GetValue<double>() >= hoverBounds["nameBottom"]!.GetValue<double>()
                && hoverBounds["top"]!.GetValue<double>() > hoverBounds["titleBottom"]!.GetValue<double>(), hoverBounds);
            await CaptureFullWindowAsync("name-link");
            await CaptureFullWindowAsync("minutes-namehover");
            File.Copy(Path.Combine(folder, "name-link.png"), Path.Combine(folder, "name-hover.png"), overwrite: true);
            await Page.MovePointerAsync(1, 1);

            var previous = Detail.CurrentVersion!.Id;
            await RegenerateAsync(previous);
            var regenerated = Detail.CurrentVersion!.Id;
            await ClickAsync("#minutes-updated [data-action='previousVersion']");
            await WaitAsync(async () => Page.IsShown && !window.Minutes.IsVisible && window.Minutes.ReaderVersion?.Id == previous
                && Detail.CurrentVersion?.Id == regenerated && await IsTrueAsync("""
                    !document.querySelector('#minutes-history').hidden && !document.querySelector('#minutes-restore').disabled &&
                    document.querySelector('#minutes-document').textContent.includes('本次确认发布包的校验步骤')
                    """), "version-notice-opens-previous-preview");
            await CheckPrimaryButtonColorsAsync();
            await ClickAsync("#minutes-restore");
            await WaitAsync(async () => Detail.CurrentVersion?.Id == previous && Detail.Versions.Any(version => version.Id == regenerated)
                && await IsTrueAsync("document.querySelector('#minutes-history').hidden"), "history-restores-previous-version");

            await RegenerateAsync(previous);
            var displayed = Stopwatch.StartNew();
            await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-updated').hidden"), "version-notice-expires");
            Record("version-notice-three-second-timeout", displayed.Elapsed.TotalSeconds is >= 2.2 and <= 3.5,
                new { observedSeconds = displayed.Elapsed.TotalSeconds });
        }
        finally
        {
            services.SettingsService.DeleteTextApiKey();
            services.Settings.TextApiBaseUrl = apiUrl;
            services.Settings.TextApiModel = apiModel;
            await services.FollowUps.SaveSettingsAsync(savedPreferences);
            window.Width = 1320;
        }
    }

    private async Task RegenerateAsync(Guid previous)
    {
        await CheckDialogAsync("regenerate", "重新整理会议", confirm: true);
        await WaitAsync(async () => Detail.CurrentVersion is { } current && current.Id != previous && Detail.Meeting.CandidateVersionId is null
            && await IsTrueAsync("""
                (() => {
                    const alert = document.querySelector('#minutes-updated');
                    return !alert.hidden && alert.querySelector('[role=status]').textContent === '已更新为新版纪要' &&
                        alert.querySelector('button').textContent === '查看旧版' &&
                        document.querySelector('#minutes-document').textContent.includes('更新后的纪要包含');
                })()
                """), "regenerated-minutes-are-used-automatically");
    }

    private async Task CheckResponsiveReaderAsync()
    {
        await WaitAsync(() => Task.FromResult(!window.StatusPanel.IsVisible), "previous-toast-has-finished");
        await UiTourRunner.ResizeForTourAsync(window, 96, 960, 880);
        foreach (var width in new[] { 960, 1050, 1279, 1280, 1320, 1600 })
        {
            window.Width = width;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var wide = width >= 1280;
            await WaitAsync(() => IsTrueAsync(wide
                ? "document.querySelector('#minutes-scroll').dataset.wide === 'true' && !document.querySelector('#minutes-sidebar').hidden"
                : "document.querySelector('#minutes-scroll').dataset.wide === 'false' && document.querySelector('#minutes-sidebar').hidden"),
                $"reader-column-breakpoint-{width}");
            await JsAsync("document.querySelector('#minutes-scroll').scrollTop = 0");
            var layout = JsonNode.Parse(await JsAsync("""
                (() => {
                    const page = document.querySelector('#minutes-scroll');
                    const doc = document.querySelector('#minutes-document');
                    const sidebar = document.querySelector('#minutes-sidebar');
                    const side = sidebar.getBoundingClientRect();
                    const body = doc.getBoundingClientRect();
                    const chapter = doc.querySelector('.minutes-section + .minutes-section');
                    const action = doc.querySelector('#minutes-action-0');
                    const positions = [...action.children].map(child => child.getBoundingClientRect().left);
                    const titles = [...doc.querySelectorAll('#minutes-discussion h3 .minutes-topic-time')].map(node => node.textContent);
                    return {documentWidth: body.width, sidebarWidth: side.width, wideSideBySide: side.left > body.right,
                        innerWidth, layoutWidth: page.clientWidth - 2 * parseFloat(getComputedStyle(page).paddingInlineStart),
                        sticky: getComputedStyle(sidebar).position === 'sticky', noOverflow: page.scrollWidth <= page.clientWidth + 1,
                        leftMargin: body.left, rightMargin: page.clientWidth - body.right,
                        lineHeight: getComputedStyle(doc).lineHeight, fontSize: getComputedStyle(doc).fontSize,
                        noDivider: getComputedStyle(chapter).borderTopWidth === '0px', numbered: !!doc.querySelector('#minutes-decisions > ol'),
                        actionInOrder: positions.every((left, index) => index === 0 || left > positions[index - 1]),
                        timestamps: titles.join(',')};
                })()
                """))!;
            double Number(string key) => layout[key]!.GetValue<double>();
            bool Flag(string key) => layout[key]!.GetValue<bool>();
            var cardWidth = Number("documentWidth");
            var correctWidth = Math.Abs(window.ActualWidth - width) < 2 && cardWidth <= 601 && Flag("noOverflow");
            var correctColumns = wide ? Math.Abs(Number("sidebarWidth") - 280) < 1 && Flag("wideSideBySide") && Flag("sticky")
                : Math.Abs(Number("leftMargin") - Number("rightMargin")) < 2 &&
                    Math.Abs(cardWidth - Math.Min(600, Number("layoutWidth"))) < 2 && Number("sidebarWidth") == 0;
            var correctType = Flag("noDivider") && Flag("numbered") && Flag("actionInOrder") &&
                layout["fontSize"]!.GetValue<string>() == "16px" && layout["lineHeight"]!.GetValue<string>() == "28px" &&
                layout["timestamps"]!.GetValue<string>() == "00:02,00:48";
            Record($"reader-layout-{width}", correctWidth && correctColumns && correctType,
                new { outerWidth = window.ActualWidth, layout });
            if (width is 1050 or 1320 or 1600) await CaptureFullWindowAsync($"minutes-{width}", width);
        }

        await ClickAsync("#minutes-side-outline [data-jump='minutes-discussion']");
        await WaitAsync(() => IsTrueAsync("document.activeElement.id === 'minutes-discussion' && document.querySelector('#minutes-scroll').scrollTop > 0"),
            "outline-jumps-to-section");
        await ClickAsync("#minutes-side-actions [data-jump='minutes-action-0']");
        await WaitAsync(() => IsTrueAsync("document.activeElement.id === 'minutes-action-0'"), "my-action-jumps-to-row");
        var meeting = Detail.Meeting.Id;
        var first = Detail.Source.Lines[0].UtteranceId;
        await ClickAsync("#minutes-side-people [data-index='0']");
        await WaitAsync(() => Task.FromResult(window.Pages.SelectedIndex == (int)AppPage.Transcript &&
            window.Detail.Sentences.SelectedItem is UtteranceRow row && row.Model.Id == first), "participant-jumps-to-first-statement");
        await OpenAsync(meeting);
    }

    private async Task CaptureReaderV3Async(Guid meeting)
    {
        var view = window.MinutesWebHost.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>().Single();
        foreach (var (dpi, width, height) in new[] { (96, 900, 620), (120, 1536, 864), (96, 1366, 768) })
        {
            window.Navigate(AppPage.Today);
            await UiTourRunner.ResizeForTourAsync(window, dpi, width, height);
            await OpenAsync(meeting);
            view.ZoomFactor *= (dpi / 96.0) / JsonSerializer.Deserialize<double>(await JsAsync("devicePixelRatio"));
            await JsAsync("$('#minutes-scroll').scrollTop = 0");
            await WaitAsync(() => IsTrueAsync($"Math.abs(devicePixelRatio - {dpi}/96) < .01 && !document.getAnimations().length && $('#minutes-scroll').scrollWidth <= $('#minutes-scroll').clientWidth && !!$('.minutes-my-action:first-child')"), "reader-v3-layout-" + width);
            if (width != 900) await CaptureFullWindowAsync($"minutes-{width * dpi / 96}");
        }
        using (AppearanceResources.OverrideDarkForTesting(true))
        {
            await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", """{"features":[{"name":"prefers-color-scheme","value":"dark"},{"name":"prefers-reduced-motion","value":"reduce"}]}""");
            await WaitAsync(() => IsTrueAsync("getComputedStyle(document.body).backgroundColor === 'rgb(24, 28, 35)'"), "reader-v3-dark");
            await CaptureFullWindowAsync("minutes-dark");
        }
        await view.CoreWebView2.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia", "{}");
        Record("reader-record-disabled-reason", !window.TopRecord.IsEnabled && window.TopRecord.Opacity is > 0 and < 1 && Equals(window.TopRecord.Background, window.FindResource("Brush.Button.Primary")) && Equals(window.TopRecord.ToolTip, "此会话未启用录音服务"));
        await WaitForHoverAsync(JsonSerializer.Serialize(".minutes-inline-mark"), "$('#minutes-name-tooltip:not([hidden])')?.textContent === '你在 00:14 记了一下' && $('#minutes-name-tooltip').getBoundingClientRect().bottom <= innerHeight && !!$('#minutes-sidebar .minutes-mark')", "reader-pip-inline-and-unmatched");
        await CaptureFullWindowAsync("minutes-mark");
        await Page.MovePointerAsync(1, 1);
        await ClickAsync(".minutes-topic-time");
        await WaitAsync(async () => window.MinutesPlaybackPosition > 2700 && await IsTrueAsync("!$('#minutes-player').hidden && $('#player-seek').max > 100000"), "reader-timestamp-plays-recording");
        await WaitAsync(() => IsTrueAsync("(() => { const bar = $('#minutes-player').getBoundingClientRect(), doc = $('#minutes-document').getBoundingClientRect(); return Math.abs(bar.left-doc.left) < 1 && Math.abs(bar.width-doc.width) < 1 && $('#minutes-scroll').getBoundingClientRect().bottom <= bar.top; })()"), "reader-player-reserves-column");
        foreach (var speed in new[] { 1.5, 2, 1 })
        {
            await ClickAsync("#player-rate");
            await WaitAsync(async () => window.MinutesPlayerForDiagnostics.SpeedRatio == speed && await IsTrueAsync($"parseFloat($('#player-rate').textContent) === {JsonSerializer.Serialize(speed)}"), $"reader-player-speed-{speed}");
            if (speed == 1.5) await CaptureFullWindowAsync("minutes-player");
        }
        await ClickAsync("#player-toggle");
        await WaitAsync(() => IsTrueAsync("$('#player-toggle').textContent === '播放'"), "reader-player-pauses");
        await JsAsync("$('#player-seek').value = 48000; $('#player-seek').dispatchEvent(new Event('change'))");
        await ClickAsync("#player-toggle");
        await WaitAsync(() => Task.FromResult(window.MinutesPlaybackPosition is >= 48000 and < 51000), "reader-seek-resumes-at-position");
        await ClickAsync("#player-close");
        await WaitAsync(async () => window.MinutesPlaybackPosition == 0 && await IsTrueAsync("$('#minutes-player').hidden && !parseFloat(getComputedStyle(document.body).paddingBottom)"), "reader-player-closes");
        var bounds = JsonNode.Parse(await JsAsync("(() => { const section = $('#minutes-my-actions'); section.scrollIntoView({block:'center'}); return section.getBoundingClientRect().toJSON(); })()"));
        Record("reader-action-columns", await IsTrueAsync("new Set($$('.minutes-action-task').map(n => n.offsetLeft)).size === 1 && $('.minutes-my-action .minutes-anchor-text').textContent === '顾明轩（我）'"), bounds);
        await CaptureAsync("minutes-actions");
    }

    private async Task CheckPrimaryButtonColorsAsync()
    {
        if (await IsTrueAsync("matchMedia('(forced-colors: active)').matches")) return;
        await Page.MovePointerAsync(1, 1);
        await WaitAsync(() => IsTrueAsync("""
            (() => {
                const style = getComputedStyle(document.querySelector('#minutes-restore'));
                return style.backgroundImage.includes('gradient') && style.color === 'rgb(255, 255, 255)';
            })()
            """), "minutes-primary-default");
        await WaitForHoverAsync(JsonSerializer.Serialize("#minutes-restore"), """
            (() => {
                const button = document.querySelector('#minutes-restore');
                return button.matches(':hover') && getComputedStyle(button).filter.includes('brightness');
            })()
            """, "minutes-primary-hover");
        await Page.MovePointerAsync(1, 1);
    }

    private async Task WaitForHoverAsync(string selectorJson, string assertion, string name)
    {
        JsonNode? target = null;
        try
        {
            await WaitAsync(async () =>
            {
                if (target is not null && await IsTrueAsync(assertion)) return true;
                target = JsonNode.Parse(await JsAsync($$"""
                    (() => {
                        const element = document.querySelector({{selectorJson}});
                        if (!element) return null;
                        const rect = element.getBoundingClientRect();
                        const x = rect.x + rect.width / 2;
                        const y = rect.y + rect.height / 2;
                        const hit = document.elementFromPoint(x, y);
                        const hitTarget = element.contains(hit);
                        if (!hitTarget) element.scrollIntoView({block: 'center', behavior: 'instant'});
                        return {x, y, hitTarget, hit: hit?.id || hit?.className || hit?.tagName,
                            hovered: element.matches(':hover'), background: getComputedStyle(element).backgroundColor};
                    })()
                    """));
                if (target?["hitTarget"]?.GetValue<bool>() == true)
                    await Page.MovePointerAsync(target["x"]!.GetValue<double>(), target["y"]!.GetValue<double>());
                return false;
            }, name);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException(error.Message + " · " + target?.ToJsonString(), error);
        }
    }

    private async Task CheckMenusAsync()
    {
        string? copied = null, opened = null;
        window.Minutes.DiagnosticCopy = text => copied = text;
        window.Minutes.DiagnosticOpenPath = path => opened = path;
        await ClickAsync("#minutes-more");
        await WaitAsync(() => IsTrueAsync("""
            !document.querySelector('#minutes-menu').hidden &&
            ['edit','history','metadata','regenerate'].every(action =>
                !document.querySelector(`[data-action="${action}"]`).hidden) &&
            !document.querySelector('#minutes-export').hidden
            """), "more-menu");
        await CaptureAsync("minutes-more");

        await ClickAsync("[data-action='edit']");
        await WaitAsync(() => Task.FromResult(window.Minutes.EditPanel.IsVisible && window.Minutes.HasUnsavedMinutesEdit), "edit-workspace");
        Raise(window.Minutes.CancelEdit);
        await WaitAsync(() => Task.FromResult(Page.IsShown), "edit-return");
        await MenuActionAsync("history");
        await WaitAsync(() => IsTrueAsync("!document.querySelector('#minutes-history').hidden && document.querySelector('#minutes-versions').options.length > 0"), "history-workspace");
        await ClickAsync("[data-action='closeHistory']");
        await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-history').hidden && document.querySelector('#minutes-scroll').getAttribute('aria-busy') !== 'true'"), "history-return");
        await MenuActionAsync("metadata");
        await WaitAsync(() => Task.FromResult(window.Minutes.Metadata.IsVisible), "metadata-workspace");
        Raise(window.Minutes.ReturnFromMetadata);
        await WaitAsync(() => Task.FromResult(Page.IsShown), "metadata-return");

        await CheckDialogAsync("exportHtml", "导出固定 HTML 纪要");
        await CheckDialogAsync("exportText", "导出纪要文字");
        await CheckDialogAsync("regenerate", "重新整理会议", confirm: false);
        await MenuActionAsync("openHtml", export: true);
        await WaitAsync(() => Task.FromResult(opened is not null && File.Exists(opened)), "open-local-html");
        Record("local-html-identical", await File.ReadAllTextAsync(opened!) == Detail.CurrentVersion!.Artifact.Html);
        if (window.Minutes.ReaderArchive is { Folder: { } directory, MinutesFile: { } html } && Directory.Exists(directory))
        {
            await MenuActionAsync("locateMinutes");
            await WaitAsync(() => Task.FromResult(opened == html && File.Exists(html)), "locate-minutes");
            if (window.Minutes.ReaderArchive.TranscriptFile is { } markdown)
            {
                await MenuActionAsync("locateTranscript");
                await WaitAsync(() => Task.FromResult(opened == markdown && File.Exists(markdown)), "locate-transcript");
            }
            await MenuActionAsync("archive");
            await WaitAsync(() => Task.FromResult(opened == directory), "open-archive");
        }
        else Record("open-archive", false, "The selected meeting has no available archive path.");
        await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-scroll').getAttribute('aria-busy') !== 'true'"), "archive-action-return");
        await ClickAsync("[data-action='copy']");
        await WaitAsync(() => Task.FromResult(Detail.CurrentVersion is { } version && copied == ApprovedMinutesTemplate.CurrentPlainText(version.Artifact)), "copy-canonical-text");
    }

    private async Task CheckDialogAsync(string action, string title, bool? confirm = null)
    {
        await PrepareMenuAsync(export: !confirm.HasValue);
        var captions = new HashSet<string>(StringComparer.Ordinal);
        var dialogTimeout = TimeSpan.FromSeconds(25);
        nint FindDialog()
        {
            nint match = 0;
            EnumWindows((handle, _) =>
            {
                GetWindowThreadProcessId(handle, out var process);
                if (process != Environment.ProcessId || !IsWindowVisible(handle)) return true;
                var caption = new StringBuilder(256);
                if (GetWindowText(handle, caption, caption.Capacity) > 0)
                {
                    captions.Add(caption.ToString());
                    if (caption.ToString() == title) { match = handle; return false; }
                }
                return true;
            }, 0);
            return match;
        }
        var dismissed = Task.Run(async () =>
        {
            var started = Stopwatch.StartNew();
            while (started.Elapsed < dialogTimeout)
            {
                var handle = FindDialog();
                if (handle != 0)
                {
                    var posted = confirm == true ? await window.Dispatcher.InvokeAsync(() =>
                    {
                        var dialog = window.OwnedWindows.OfType<DangerConfirmationDialog>().FirstOrDefault(item => item.IsVisible && item.Title == title);
                        if (dialog is null) return false;
                        Raise(dialog.ConfirmButton);
                        return true;
                    }) : PostMessage(handle, 0x0010, 0, 0);
                    if (!posted) return false;
                    while (IsWindow(handle) && started.Elapsed < dialogTimeout) await Task.Delay(60);
                    return !IsWindow(handle);
                }
                await Task.Delay(60);
            }
            return false;
        });
        await ClickAsync($"[data-action='{action}']", dialogTimeout);
        var closed = await dismissed;
        Record(action + (confirm == true ? "-dialog-opened-and-confirmed" : "-dialog-opened-and-dismissed"), closed, closed ? null : captions.Order().ToArray());
        if (closed) await WaitAsync(() => IsTrueAsync(MenuIdle), action + "-dialog-bridge-idle");
    }

    private async Task CheckNoClassicSwitchAsync()
    {
        await PrepareMenuAsync(export: false);
        Record("native-reader-switch-absent", Page.IsShown && !window.Minutes.IsVisible && await IsTrueAsync("""
            !document.body.textContent.includes('切回旧版') && !document.querySelector('[data-action="classic"]')
            """));
        await ClickAsync("#minutes-more");
    }

    private async Task EscapeDrawerAsync()
    {
        await JsAsync("document.activeElement.dispatchEvent(new KeyboardEvent('keydown', {key:'Escape', bubbles:true}))");
        await WaitAsync(() => IsTrueAsync("document.querySelector('#minutes-evidence').getAttribute('aria-hidden') === 'true' && !!document.activeElement.dataset.evidence"), "escape-restores-focus");
    }

    private async Task<JsonNode> ScrollAsync()
    {
        await JsAsync("""
            (() => {
                const page = document.querySelector('#minutes-scroll');
                const samples = [];
                let last;
                const step = now => {
                    if (last !== undefined) samples.push(now - last);
                    last = now;
                    const progress = samples.length / 45;
                    page.scrollTop = (page.scrollHeight - page.clientHeight) * progress;
                    if (samples.length < 45) requestAnimationFrame(step);
                    else requestAnimationFrame(() => {
                        page.scrollTop = page.scrollHeight;
                        const ordered = samples.sort((a,b) => a-b);
                        window.minutesScrollCheck = { scrollTop: page.scrollTop, scrollHeight: page.scrollHeight, frames: ordered.length,
                            p95Ms: ordered[Math.ceil(ordered.length * .95) - 1], maxMs: ordered.at(-1),
                            horizontalOverflow: page.scrollWidth > page.clientWidth + 1,
                            bottom: page.scrollTop > page.clientHeight && page.scrollTop + page.clientHeight >= page.scrollHeight - 2 };
                    });
                };
                requestAnimationFrame(step);
            })()
            """);
        await WaitAsync(() => IsTrueAsync("!!window.minutesScrollCheck"), "scroll-frame-sample");
        return JsonNode.Parse(await JsAsync("window.minutesScrollCheck"))!;
    }

    private async Task MenuActionAsync(string action, bool export = false)
    {
        await PrepareMenuAsync(export);
        await ClickAsync($"[data-action='{action}']");
    }

    private async Task PrepareMenuAsync(bool export)
    {
        var started = Stopwatch.StartNew();
        while (!await IsTrueAsync(MenuIdle))
        {
            if (started.Elapsed > TimeSpan.FromSeconds(8)) throw new InvalidOperationException("Earlier minutes action is still pending.");
            await Task.Delay(45);
        }
        await ClickAsync("#minutes-more");
        if (export) await ClickAsync("#minutes-export");
    }

    private async Task ClickAsync(string selector, TimeSpan? timeout = null)
    {
        var result = await JsAsync($$"""
            (() => {
                const node = document.querySelector({{JsonSerializer.Serialize(selector)}});
                if (!node || node.disabled || !node.getClientRects().length) return false;
                node.scrollIntoView({block: 'nearest'});
                node.click();
                return true;
            })()
            """, timeout);
        if (result != "true") throw new InvalidOperationException("Control unavailable: " + selector);
    }

    private async Task CaptureAsync(string name)
    {
        var path = Path.Combine(folder, name + ".png");
        await Task.Delay(500); // Let the drawer animation settle before the evidence capture.
        await Page.CaptureAsync(path);
        Record(name + "-screenshot", File.Exists(path) && new FileInfo(path).Length > 1024);
    }

    private async Task CaptureFullWindowAsync(string name, int? width = null)
    {
        var path = Path.Combine(folder, name + ".png");
        await UiTourRunner.CapturePageAsync(window, path, outputWidth: width);
        Record(name + "-screenshot", File.Exists(path) && new FileInfo(path).Length > 1024);
    }

    private Task<string> JsAsync(string script, TimeSpan? timeout = null) => Page.EvalAsync(script).WaitAsync(timeout ?? TimeSpan.FromSeconds(6));
    private async Task<bool> IsTrueAsync(string script) => await JsAsync(script) == "true";

    private async Task WaitAsync(Func<Task<bool>> predicate, string name)
    {
        var started = Stopwatch.StartNew();
        while (!await predicate())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(10)) throw new InvalidOperationException("Check timed out: " + name);
            await Task.Delay(45);
        }
        Record(name, true);
    }

    private void Record(string name, bool success, object? detail = null) => _checks.Add(new(name, success, detail));
    private static void Raise(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private delegate bool EnumWindow(nint handle, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint handle);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint handle, StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint handle, uint message, nint parameter, nint data);
}
