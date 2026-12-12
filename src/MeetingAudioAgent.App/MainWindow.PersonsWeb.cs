using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.App.Views;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;
using Button = System.Windows.Controls.Button;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBox = System.Windows.Controls.TextBox;

namespace MeetingAudioAgent.App;

public partial class MainWindow
{
    private WebSurface? _personsWeb;
    private Guid? _webPersonId;
    private Guid? _webSelfId;
    private bool _webShowingMe = true;
    private Guid? _webSnapshotPersonId;
    private PersonProfile[] _webPersons = [];
    private IReadOnlyList<PersonsView.SampleRow> _webSamples = [];
    private IReadOnlyDictionary<string, CompanionFact> _webFacts = new Dictionary<string, CompanionFact>();
    private CompanionPersonMemory? _webRelationship;
    private TimeZoneInfo _webRelationshipZone = TimeZoneInfo.Utc;
    private CancellationTokenSource? _personLoading;
    private long _personLoadRevision;
    private bool _personActionRunning;
    private IReadOnlyList<CompanionHabit> _webHabits = [];

    internal WebSurface? PersonsWebSurface => _personsWeb;

    private void ConfigurePersonsWeb()
    {
        if (!App.WebUiEnabled) return;
        Persons.SamplePlaybackChanged += (_, _) =>
        {
            if (!PersonsWebHost.IsVisible) return;
            _personsWeb?.Push("sample-playback", new { id = Persons.PlayingSampleId, error = Persons.SamplePlaybackError });
        };
        PersonsWebHost.IsVisibleChanged += async (_, _) =>
        {
            if (PersonsWebHost.IsVisible) await StartPersonsWebAsync();
            else
            {
                _personLoadRevision++;
                _personLoading?.Cancel();
                Persons.StopSample();
            }
        };
        ViewModel.Refreshed += (_, _) =>
        {
            if (!PersonsWebHost.IsVisible || _personActionRunning || _webPersons.SequenceEqual(ViewModel.Persons)) return;
            RefreshCompanionPersonPanel();
        };
        Closed += (_, _) =>
        {
            _personLoading?.Cancel();
            _personsWeb?.Dispose();
        };
        PersonsWebHost.Visibility = Visibility.Visible;
        Persons.Visibility = Visibility.Collapsed;
    }

    private async Task StartPersonsWebAsync()
    {
        if (_personsWeb is null)
        {
            var surface = new WebSurface(PersonsWebHost, Path.Combine(_services.Paths.CacheDirectory, "web-ui"), "persons.html", HandlePersonsWebAsync);
            surface.PageReady += async (_, _) => await LoadPersonMemoryAsync();
            surface.Failed += (_, _) => ShowWebPageError(PersonsWebHost, "人物页暂不可用", surface.FailureReason);
            _personsWeb = surface;
            await surface.StartAsync();
        }
        else if (_personsWeb.IsReady) await LoadPersonMemoryAsync();
    }

    internal Task OpenPersonMemoryAsync(Guid personId)
    {
        _webShowingMe = false;
        _webPersonId = personId;
        var alreadyOpen = PersonsWebHost.IsVisible;
        Navigate(AppPage.Persons);
        if (!App.WebUiEnabled) Persons.SelectPerson(personId);
        return alreadyOpen ? LoadPersonMemoryAsync() : Task.CompletedTask;
    }

    internal async Task OpenMeAsync()
    {
        _webShowingMe = true;
        var alreadyOpen = PersonsWebHost.IsVisible;
        Navigate(AppPage.Persons);
        if (alreadyOpen) await LoadPersonMemoryAsync();
        else if (!App.WebUiEnabled && _services.FollowUps.ConfiguredSelfPersonId is { } self)
            Persons.SelectPerson(self);
    }

    internal void RefreshCompanionPersonPanel()
    {
        if (!_personActionRunning && PersonsWebHost.IsVisible && _personsWeb?.IsReady == true) _ = LoadPersonMemoryAsync();
    }

    private async Task LoadPersonMemoryAsync()
    {
        if (!PersonsWebHost.IsVisible || _personsWeb is not { IsReady: true } web) return;
        _personLoadRevision++;
        _personLoading?.Cancel();
        using var load = new CancellationTokenSource();
        _personLoading = load;
        try
        {
            var center = await Task.Run(() => _services.FollowUps.ReadStoredCenterAsync(load.Token), load.Token);
            if (!Current()) return;
            _webPersons = center.Persons.ToArray();
            var self = _webPersons.FirstOrDefault(item => item.Id == center.Settings.SelfPersonId);
            _webSelfId = self?.Id;
            var person = _webShowingMe ? self : _webPersons.FirstOrDefault(item => item.Id == _webPersonId);
            _webShowingMe |= person is null || person.Id == _webSelfId;
            person = _webShowingMe ? self : person;
            _webPersonId = person?.Id;
            if (_webSnapshotPersonId != _webPersonId)
            {
                _webSnapshotPersonId = _webPersonId;
                _webFacts = new Dictionary<string, CompanionFact>();
                _webRelationship = null;
                _webSamples = [];
                _webHabits = [];
            }
            var commitments = center.Tasks.Where(task => task.State is FollowUpTaskState.Open or FollowUpTaskState.Completed or FollowUpTaskState.Archived)
                .ToLookup(task => task.Direction);
            web.Push("people", new
            {
                persons = _webPersons.Select(item => new { item.Id, item.Name, item.SampleCount }),
                selected = _webPersonId,
                self = _webSelfId,
                selfAliases = self is null ? [] : PersonAliases.ForProfile(self, self.Id),
                promisedCount = commitments[FollowUpDirection.Promised].Count(),
                waitingCount = commitments[FollowUpDirection.Waiting].Count(),
                showingMe = _webShowingMe,
                badges = PersonBadges(center),
                outfits = Achievements.Outfits(PersonBadges(center), Achievements.AllUnlocked(_services.Paths.DataRoot)),
                outfit = Achievements.Selected(_services.Paths.DataRoot), allUnlocked = Achievements.AllUnlocked(_services.Paths.DataRoot),
                covers = Achievements.Covers(MinutesCount(), Achievements.AllUnlocked(_services.Paths.DataRoot)),
                cover = Achievements.SelectedCover(_services.Paths.DataRoot),
                firsts = PipMilestones.Firsts(MilestoneMeetings()).Select(first => new
                {
                    first.Key, first.Title, date = first.Date.ToString("yyyy年M月d日", CultureInfo.InvariantCulture),
                    meeting = first.MeetingId, first.MeetingTitle
                }),
                stickers = PipNotes.Stickers(MeetingTopics.Find(ViewModel.Recordings.Select(row => row.Meeting)
                    .OfType<MeetingSummary>().Where(meeting => meeting.HasMinutes && meeting.StartUtc is not null)
                    .Select(meeting => (meeting.Id, meeting.Title)))).Take(16).Select(sticker => new { sticker.Label, sticker.Meetings, sticker.Level }),
                birthday = _services.Pip.ReadBirthday() is { } birthday ? $"{birthday.Month:00}-{birthday.Day:00}" : null,
                aliases = person is null ? [] : PersonAliases.ForProfile(person, _webSelfId),
                readOnly = _services.IsReviewOnly
            });
            if (person is null) return;
            if (_webShowingMe)
            {
                LoadMyPromises(person.Id, commitments, center.Settings.TimeZoneId, web);
                await Task.WhenAll(LoadMyHabitsAsync(person.Id), LoadVoiceSamplesAsync(person));
            }
            else await Task.WhenAll(LoadRelationshipAsync(person), LoadVoiceSamplesAsync(person));
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (Current()) SetStatus("未能读取人物档案：" + error.Message, StatusTone.Warning);
        }
        finally { if (ReferenceEquals(_personLoading, load)) _personLoading = null; }

        bool Current() => ReferenceEquals(_personLoading, load) && !load.IsCancellationRequested && PersonsWebHost.IsVisible;

        async Task LoadRelationshipAsync(PersonProfile person)
        {
            try
            {
                var data = await Task.Run(async () =>
                {
                    var companion = _services.Companion;
                    var memory = await companion.GetPersonMemoryAsync(person.Id, load.Token);
                    var decided = memory.LastMet?.MeetingId is { } lastMeeting
                        ? await _services.FollowUps.ReadMeetingDecisionsAsync(lastMeeting, load.Token) : Array.Empty<string>();
                    return (Memory: memory, companion.ReadSettings().PersonMemoryEnabled, companion.TimeZoneId, Decided: decided);
                }, load.Token);
                if (!Current()) return;
                var relationship = data.Memory;
                var zone = MeetingTime.GetTimeZone(data.TimeZoneId);
                CachePersonFacts(relationship, zone);
                web.Push("person", new
                {
                    id = person.Id,
                    memoryEnabled = data.PersonMemoryEnabled,
                    meetings = PersonGroup(relationship.Meetings, zone),
                    fromThem = PersonGroup(relationship.FromThem, zone),
                    fromYou = PersonGroup(relationship.FromYou, zone),
                    topics = PersonGroup(relationship.Topics, zone),
                    lastMet = relationship.LastMet is { } met ? PersonFact(met, zone) : null,
                    lastDecided = data.Decided
                });
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Current()) web.Push("person-unavailable", new { id = person.Id, message = error.Message });
            }
        }

        async Task LoadVoiceSamplesAsync(PersonProfile person)
        {
            var samplesPublished = false;
            try
            {
                var samples = await Persons.GetSampleRowsAsync(person.Id, load.Token);
                if (!Current()) return;
                _webSamples = samples;
                var zone = MeetingTime.GetTimeZone(_services.Settings.MeetingsTimeZoneId);
                web.Push("voice-samples", new
                {
                    id = person.Id,
                    learningPaused = person.PageLearningPaused,
                    canLearn = _services.Voice is IMeetingPageVoiceEnrollment,
                    samples = samples.Select(row => new { row.Model.Id, row.Model.IsMeetingCandidate,
                        automatic = row.Model.FromAutomaticMeetingPage, verified = row.Model.LearningProof?.VerifiedBy.HasValue == true,
                        supplement = row.Model.LearningProof?.IsSupplement == true, row.Source, when = PersonTime(row.CreatedAt, zone), row.ModelVersion, row.Provenance, row.Model.IsPaused, row.Model.ReviewReason, row.Model.ReviewHistory, compatible = _services.Voice.IsCompatibleReference(row.Model) }),
                    playing = Persons.PlayingSampleId
                });
                samplesPublished = true;
                var review = await Task.Run(() =>
                {
                    var candidates = _services.IsReviewOnly ? [] : _services.Engine.GetEnrollmentCandidates(person.Id,
                        samples.Select(row => row.Model).ToArray(), load.Token);
                    load.Token.ThrowIfCancellationRequested();
                    var corrections = _services.Engine.GetVoiceReviewSourceCounts(person.Id);
                    return new { id = person.Id, candidates, corrections };
                }, load.Token);
                if (Current()) web.Push("voice-sample-review", review);
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Current()) web.Push("samples-unavailable", new { id = person.Id, samplesPublished, message = error.Message });
            }
        }

        async Task LoadMyHabitsAsync(Guid personId)
        {
            try
            {
                var data = await ReadMyHabitsAsync(load.Token);
                if (!Current()) return;
                _webHabits = data.Habits;
                web.Push("my-habits", new { id = personId, habits = HabitsView(data) });
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (Current()) web.Push("habits-unavailable", new { id = personId, message = error.Message });
            }
        }
    }

    private void CachePersonFacts(CompanionPersonMemory relationship, TimeZoneInfo zone)
    {
        _webRelationship = relationship;
        _webRelationshipZone = zone;
        _webFacts = relationship.Meetings.Concat(relationship.FromThem).Concat(relationship.FromYou).Concat(relationship.Topics)
            .Concat(relationship.LastMet is { } last ? [last] : Array.Empty<CompanionFact>())
            .DistinctBy(fact => fact.Id).ToDictionary(fact => fact.Id);
    }

    private static string? PersonTime(DateTimeOffset? value, TimeZoneInfo zone) => value is { } known
        ? TimeZoneInfo.ConvertTime(known, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : null;

    private static object PersonGroup(IReadOnlyList<CompanionFact> facts, TimeZoneInfo zone, int previewCount = 5) => new
    {
        count = facts.Count,
        rows = facts.Take(previewCount).Select(fact => PersonFact(fact, zone))
    };

    private static object PersonFact(CompanionFact fact, TimeZoneInfo zone) => new
    {
        fact.Id,
        fact.Text,
        time = PersonTime(fact.TimeUtc, zone),
        state = fact.TaskState switch
        {
            FollowUpTaskState.Open => "待完成",
            FollowUpTaskState.Completed => "已完成",
            FollowUpTaskState.Archived => "已归档",
            _ => null
        },
        canOpenMeeting = fact.MeetingId.HasValue,
        evidence = fact.Evidence.Select(evidence => new
        {
            title = evidence.MeetingTitle,
            time = PersonTime(evidence.SpokenAt ?? evidence.MeetingStartUtc ?? fact.TimeUtc, zone),
            offset = evidence.StartMs is { } offset ? ViewModels.MainViewModel.FormatTime(offset) : null,
            text = evidence.OriginalText,
            evidence.Speaker,
            isQuote = evidence.UtteranceId != Guid.Empty && evidence.SourceAvailable
        }).ToArray()
    };

    private void LoadMyPromises(Guid personId, ILookup<FollowUpDirection?, FollowUpTask> commitments, string? timeZoneId, WebSurface web)
    {
        CompanionFact[] Facts(FollowUpDirection direction) => commitments[direction]
            .OrderBy(task => task.State).ThenBy(task => task.DueUtc ?? DateTimeOffset.MaxValue).ThenByDescending(task => task.UpdatedAtUtc)
            .Select(task => new CompanionFact(task.Id, task.DisplayTitle, task.DueUtc,
                task.Evidence.FirstOrDefault()?.MeetingId, task.Evidence, task.State)).ToArray();
        var promised = Facts(FollowUpDirection.Promised);
        var waiting = Facts(FollowUpDirection.Waiting);
        var zone = MeetingTime.GetTimeZone(timeZoneId);
        CachePersonFacts(new(personId, [], waiting, promised, [], null), zone);
        web.Push("my-promises", new { id = personId, fromYou = PersonGroup(promised, zone, 2), fromThem = PersonGroup(waiting, zone, 2) });
    }

    private Task<(bool Enabled, IReadOnlyList<CompanionHabit> Habits, TimeZoneInfo Zone)> ReadMyHabitsAsync(CancellationToken ct) =>
        Task.Run(async () =>
        {
            var companion = _services.Companion;
            var enabled = companion.ReadSettings().HabitsEnabled;
            var habits = enabled ? await companion.GetHabitsAsync(ct) : [];
            return (enabled, habits, MeetingTime.GetTimeZone(companion.TimeZoneId));
        }, ct);

    private object HabitsView((bool Enabled, IReadOnlyList<CompanionHabit> Habits, TimeZoneInfo Zone) data) => new
    {
        data.Enabled,
        readOnly = _services.IsReviewOnly,
        habits = data.Habits.Select(habit => new
        {
            habit.Id,
            habit.Text,
            rows = habit.Samples.SelectMany((sample, index) => sample.Evidence.Select((source, number) => new
            {
                sample = index,
                source = number,
                item = sample.ItemTitle ?? sample.Text,
                time = PersonTime(sample.RescheduledToUtc ?? sample.TimeUtc, data.Zone),
                timeLabel = sample.RescheduledToUtc.HasValue ? "改到的时间" : sample.ItemTitle is not null ? "完成时间" : "会议时间",
                source.MeetingTitle,
                when = PersonTime(source.SpokenAt ?? source.MeetingStartUtc, data.Zone),
                source.Speaker,
                text = source.OriginalText,
                canOpenQuote = source.SourceAvailable && source.UtteranceId != Guid.Empty
            })).ToArray()
        }).ToArray()
    };

    private async Task ChooseWebSelfAsync(Guid personId)
    {
        var followUps = _services.FollowUps;
        var settings = (await followUps.ReadStoredCenterAsync()).Settings;
        await followUps.SaveSettingsAsync(settings with { SelfPersonId = personId });
        _webShowingMe = true;
        _followUpsWeb?.RequestRefresh(full: true);
        CompanionFollowUpsUpdated();
        RequestCompanionEvaluation(includeMeetings: true);
    }

    private void ShowProfileMaterials()
    {
        var view = new MyProfileView();
        var dialog = new Window
        {
            Owner = this, Title = "档案资料", Content = view,
            Width = 760, Height = 660, MinWidth = 440, MinHeight = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        view.Connect(_services,
            id => { dialog.Close(); return OpenMeetingAsync(id); },
            (meeting, line, play) => { dialog.Close(); return OpenFollowUpEvidenceAsync(meeting, line, play); },
            () => dialog.Close());
        dialog.ShowDialog();
    }

    private async Task<object?> HandlePersonsWebAsync(string method, JsonElement args)
    {
        string? Arg(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        if (!PersonsWebHost.IsVisible) return null;
        if (method == "reset-learning-preview" && _services.Voice is IMeetingPageVoiceEnrollment preview)
        {
            if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览中不能重置模拟。");
            var name = Arg("name");
            if (string.IsNullOrWhiteSpace(name) && Arg("scope") != "all")
                throw new InvalidOperationException("请先选择要重置的模拟记录。");
            await preview.ResetMeetingPagePreviewAsync(name);
            return true;
        }
        if (method == "learning-log" && _services.Voice is IMeetingPageVoiceEnrollment reader)
        {
            var events = await reader.LearningEventsAsync();
            var zone = MeetingTime.GetTimeZone(_services.Settings.MeetingsTimeZoneId);
            var titles = ViewModel.Recordings.ToDictionary(row => row.Id, row => row.Name);
            return events.Select(item => new
            {
                when = PersonTime(item.Time, zone), item.Name, item.Platform, item.Result, item.Preview,
                meeting = titles.GetValueOrDefault(item.RecordingId) ?? "来源录音不可用",
                item.PairScore, item.ReferenceScore, item.Margin
            }).ToArray();
        }
        if (method.StartsWith("voice-tidy", StringComparison.Ordinal)) return await HandleVoiceTidyAsync(method, args);
        var requested = Guid.TryParse(Arg("id"), out var id) ? id : (Guid?)null;
        if (method == "memory-more" && MatchesCurrentPerson() && _webRelationship is { } relationship)
        {
            IReadOnlyList<CompanionFact> facts = Arg("group") switch
            {
                "meetings" => relationship.Meetings,
                "fromThem" => relationship.FromThem,
                "fromYou" => relationship.FromYou,
                "topics" => relationship.Topics,
                _ => []
            };
            return facts.Select(fact => PersonFact(fact, _webRelationshipZone)).ToArray();
        }
        if (_personActionRunning) return null;
        var person = _webPersons.FirstOrDefault(item => item.Id == _webPersonId);
        switch (method)
        {
            case "outfit" when args.ValueKind == JsonValueKind.Object && args.TryGetProperty("key", out var outfitKey) && outfitKey.ValueKind == JsonValueKind.String:
            {
                var center = await _services.FollowUps.ReadStoredCenterAsync();
                var chosen = Achievements.Outfits(PersonBadges(center), Achievements.AllUnlocked(_services.Paths.DataRoot)).FirstOrDefault(item => item.Key == outfitKey.GetString() && item.Unlocked);
                if (chosen is null) return null;
                Achievements.Select(_services.Paths.DataRoot, chosen.Key);
                ApplyPipOutfit();
                await LoadPersonMemoryAsync();
                return null;
            }
            case "cover" when args.ValueKind == JsonValueKind.Object && args.TryGetProperty("key", out var coverKey) && coverKey.ValueKind == JsonValueKind.String:
            {
                var cover = Achievements.Covers(MinutesCount(), Achievements.AllUnlocked(_services.Paths.DataRoot))
                    .FirstOrDefault(item => item.Key == coverKey.GetString() && item.Unlocked);
                if (cover is null) return null;
                Achievements.SelectCover(_services.Paths.DataRoot, cover.Key);
                ApplyPipOutfit();
                await LoadPersonMemoryAsync();
                return null;
            }
            case "birthday" when args.ValueKind == JsonValueKind.Object && args.TryGetProperty("value", out var birthdayValue):
            {
                // "MM-dd" from the Me card, or empty to clear. Only month and day are kept.
                var text = birthdayValue.ValueKind == JsonValueKind.String ? birthdayValue.GetString() : null;
                DateOnly? day = null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (!DateOnly.TryParseExact("2000-" + text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                        throw new InvalidOperationException("生日格式应为 月-日，例如 03-14。");
                    day = parsed;
                }
                _services.Pip.SaveBirthday(day);
                ApplyPipOutfit();
                await LoadPersonMemoryAsync();
                return null;
            }
            case "open-meeting" when args.ValueKind == JsonValueKind.Object && args.TryGetProperty("id", out var meetingId)
                && meetingId.ValueKind == JsonValueKind.String && Guid.TryParse(meetingId.GetString(), out var meetingGuid):
                await OpenMeetingAsync(meetingGuid);
                return null;
            case "unlock" when args.ValueKind == JsonValueKind.Object && args.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String:
                if (!Achievements.TryUnlock(_services.Paths.DataRoot, code.GetString()!)) throw new InvalidOperationException("口令不正确。");
                await LoadPersonMemoryAsync();
                return null;
            case "open-me":
                Persons.StopSample();
                await OpenMeAsync();
                return null;
            case "select" when requested is { } selected && _webPersons.Any(item => item.Id == selected):
                Persons.StopSample();
                _webShowingMe = selected == _webSelfId;
                _webPersonId = selected;
                await LoadPersonMemoryAsync();
                return null;
            case "refresh":
                _personActionRunning = true;
                try { await Persons.ReloadAsync(); await LoadPersonMemoryAsync(); }
                finally { _personActionRunning = false; }
                return null;
            case "memory-evidence" when MatchesCurrentPerson():
                if (ReadFact() is { } fact)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (!MatchesCurrentPerson() || !PersonsWebHost.IsVisible) return null;
                    if (int.TryParse(Arg("source"), NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < fact.Evidence.Count)
                        await OpenCompanionEvidenceAsync(fact.Evidence[index]);
                    else if (fact.MeetingId is { } meeting)
                        await OpenMeetingAsync(meeting);
                }
                return null;
            case "open-enrollment-candidate" when !_services.IsReviewOnly && person is not null && MatchesCurrentPerson():
            {
                if (!Guid.TryParse(Arg("line"), out var requestedLine)) return null;
                var revision = _personLoadRevision;
                var material = await _services.Voice.GetSamplesAsync(person.Id);
                if (revision != _personLoadRevision || !PersonsWebHost.IsVisible) return null;
                var options = await Task.Run(() => _services.Engine.GetEnrollmentCandidates(person.Id, material));
                if (revision != _personLoadRevision || !PersonsWebHost.IsVisible) return null;
                var choice = options.FirstOrDefault(candidate => candidate.UtteranceId == requestedLine);
                if (choice is null || !MatchesCurrentPerson()) throw new InvalidOperationException("候选已更新，请刷新人物页。");
                await OpenTranscriptAtAsync(choice.RecordingId, choice.UtteranceId.ToString("N"));
                Detail.Sentences.SelectedItems.Clear();
                Detail.SelectUtterance(choice.UtteranceId);
                Detail.ScopeChoice.SelectedIndex = 0;
                return null;
            }
            case "play-sample" when MatchesCurrentPerson():
                Persons.PlaySample(ReadSample());
                return null;
            case "stop-sample" when MatchesCurrentPerson():
                Persons.StopSample();
                return null;
            case "habit-open-source" when _webShowingMe && MatchesCurrentPerson():
                var sample = Index("sample");
                var source = Index("source");
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (_webShowingMe && MatchesCurrentPerson() && PersonsWebHost.IsVisible
                    && ReadHabit() is { } habit && sample >= 0 && sample < habit.Samples.Count
                    && source >= 0 && source < habit.Samples[sample].Evidence.Count)
                    await OpenCompanionEvidenceAsync(habit.Samples[sample].Evidence[source]);
                return null;
            case "reminder-settings" when _webShowingMe && MatchesCurrentPerson():
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (PersonsWebHost.IsVisible && _webShowingMe && MatchesCurrentPerson())
                    await Assistant.OpenReminderSettingsAsync(this);
                return null;
            case "quiet-settings" when _webShowingMe && MatchesCurrentPerson():
                OpenCompanionSettings();
                return null;
            case "profile-materials" when _webShowingMe && MatchesCurrentPerson():
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (PersonsWebHost.IsVisible && _webShowingMe && MatchesCurrentPerson()) ShowProfileMaterials();
                return null;
        }

        if (_services.IsReviewOnly) throw new InvalidOperationException("离线预览中不能修改。");
        _personActionRunning = true;
        try
        {
            // Native dialogs run a nested dispatcher. Yield before opening one in a WebView callback.
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (!PersonsWebHost.IsVisible) return null;
            switch (method)
            {
                case "create":
                    if (PromptPersonName("新建人物") is not { } name) return null;
                    _webPersonId = (await Persons.CreatePersonRecordAsync(name)).Id;
                    _webShowingMe = false;
                    break;
                case "create-self" when _webShowingMe:
                    if (PromptPersonName("新建本人档案") is not { } selfName) return null;
                    await ChooseWebSelfAsync((await Persons.CreatePersonRecordAsync(selfName)).Id);
                    break;
                case "choose-self" when _webShowingMe:
                    if (!Guid.TryParse(Arg("personId"), out var self) || !_webPersons.Any(item => item.Id == self))
                        throw new ArgumentException("请选择本人的人物档案。");
                    await ChooseWebSelfAsync(self);
                    break;
                case "rename" when MatchesCurrentPerson() && person is not null:
                    if (PromptPersonName("修改姓名", person.Name) is not { } newName) return null;
                    await Persons.RenamePersonRecordAsync(person.Id, newName);
                    break;
                case "pause-learning" or "resume-learning" when MatchesCurrentPerson() && person is not null
                    && _services.Voice is IMeetingPageVoiceEnrollment learning:
                    await learning.PauseLearningAsync(person.Id, method == "pause-learning");
                    await Persons.ReloadAsync();
                    break;
                case "save-aliases" when MatchesCurrentPerson() && person is not null:
                    if (!args.TryGetProperty("aliases", out var aliases) || aliases.ValueKind != JsonValueKind.Array)
                        throw new ArgumentException("请填写别名。");
                    await _services.Voice.SetPersonAliasesAsync(person.Id, aliases.EnumerateArray().Select(alias =>
                        alias.ValueKind == JsonValueKind.String ? alias.GetString()! : throw new ArgumentException("别名必须为文字。")).ToArray());
                    await Persons.ReloadAsync();
                    _followUpsWeb?.RequestRefresh(full: true);
                    RequestCompanionEvaluation(includeMeetings: true);
                    break;
                case "merge" when MatchesCurrentPerson() && person is not null:
                    if (!Guid.TryParse(Arg("target"), out var targetId) || _webPersons.FirstOrDefault(item => item.Id == targetId) is not { } target)
                        throw new ArgumentException("请选择合并目标。");
                    if (!await Persons.MergePersonRecordsAsync(person, target)) return null;
                    _webPersonId = target.Id;
                    _webShowingMe = false;
                    break;
                case "delete-person" when MatchesCurrentPerson() && person is not null:
                    if (!await Persons.DeletePersonRecordAsync(person)) return null;
                    _webPersonId = null;
                    break;
                case "pause-sample" or "resume-sample" or "transfer-sample" when MatchesCurrentPerson() && person is not null:
                {
                    var reviewed = ReadSample();
                    var nextOwner = person;
                    if (method == "transfer-sample")
                    {
                        if (!Guid.TryParse(Arg("target"), out var recipient) || recipient == person.Id ||
                            _webPersons.FirstOrDefault(p => p.Id == recipient) is not { } chosen)
                            throw new ArgumentException("请选择正确的人物。");
                        nextOwner = chosen;
                    }
                    bool paused = method != "resume-sample";
                    string reason = method switch
                    {
                        "transfer-sample" => $"人工试听后将样本从「{person.Name}」更正为「{nextOwner.Name}」，等待启用。",
                        "resume-sample" => $"人工复核确认整份声音样本属于「{person.Name}」。",
                        _ => "人工暂停样本，等待复核。"
                    };
                    if (!await DangerConfirmationDialog.ConfirmAsync(this, "复核声音样本", reason, "确认", danger: false)) return null;
                    await _services.Engine.ReviewVoiceSampleAsync(reviewed, nextOwner.Id, paused, reason);
                    await Persons.ReloadAsync();
                    break;
                }
                case "remove-sample" when MatchesCurrentPerson():
                    if (!await Persons.RemoveSampleAsync(ReadSample(), wrongPerson: !_webShowingMe)) return null;
                    break;
                case "backup":
                    return await Persons.BackupAsync() ? "声音资料已备份。" : null;
                case "memory-delete" when !_webShowingMe && MatchesCurrentPerson() && person is not null && ReadFact() is { } fact:
                    await Task.Run(() => _services.Companion.DeletePersonMemoryFact(person.Id, fact.Id));
                    await LoadPersonMemoryAsync();
                    return "已删除这条记忆。";
                case "habit-delete" or "habit-suppress" when _webShowingMe && MatchesCurrentPerson():
                    var current = ReadHabit() ?? throw new InvalidOperationException("这条习惯已更新，请刷新档案。");
                    await Task.Run(() => _services.Companion.DeleteHabit(current.Id, neverMention: method == "habit-suppress"));
                    OnCompanionHabitsChanged();
                    await LoadPersonMemoryAsync();
                    return method == "habit-suppress" ? "以后不会再提这条习惯。" : "已删除这条习惯。";
                default:
                    return null;
            }
            await LoadPersonMemoryAsync();
            return "已更新人物档案。";
        }
        finally { _personActionRunning = false; }

        bool MatchesCurrentPerson() => requested.HasValue && requested == _webPersonId;
        int Index(string key) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1;
        CompanionHabit? ReadHabit() => _webHabits.FirstOrDefault(habit => habit.Id == Arg("habit"));
        CompanionFact? ReadFact() => Arg("fact") is { } key ? _webFacts.GetValueOrDefault(key) : null;
        VoiceSampleInfo ReadSample() => Guid.TryParse(Arg("sample"), out var sampleId) &&
            _webSamples.FirstOrDefault(row => row.Model.Id == sampleId) is { } row ? row.Model
            : throw new InvalidOperationException("声音样本已更新，请刷新后重试。");
    }

    private string? PromptPersonName(string title, string value = "")
    {
        var field = new TextBox { Text = value, Margin = new Thickness(0, 0, 0, 14) };
        System.Windows.Automation.AutomationProperties.SetName(field, "人物姓名");
        var ok = new Button { Content = "保存", IsDefault = true, IsEnabled = !string.IsNullOrWhiteSpace(value), Margin = new Thickness(0, 0, 8, 0) };
        ok.SetResourceReference(StyleProperty, "Primary");
        var cancel = new Button { Content = "取消", IsCancel = true };
        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        actions.Children.Add(ok);
        actions.Children.Add(cancel);
        var content = new StackPanel { Margin = new Thickness(18) };
        content.Children.Add(MyProfileView.Text("人物姓名", "FieldLabel"));
        content.Children.Add(field);
        content.Children.Add(actions);
        var dialog = new Window { Owner = this, Title = title, Width = 340, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Content = content };
        field.TextChanged += (_, _) => ok.IsEnabled = !string.IsNullOrWhiteSpace(field.Text);
        dialog.Loaded += (_, _) => { field.Focus(); field.SelectAll(); };
        ok.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? field.Text.Trim() : null;
    }

    private Achievements.Badge[] PersonBadges(FollowUpCenter center) => Achievements.Earned(
        ViewModel.Recordings.Where(row => row.Model.State == MeetingAudioAgent.Core.Domain.RecordingState.Completed).Select(row => row.Model.DurationMs ?? 0).ToArray(),
        center.Tasks.Count(task => task.State == FollowUpTaskState.Completed && task.Direction == FollowUpDirection.Promised),
        ViewModel.Recordings.Select(row => row.Meeting).OfType<MeetingSummary>().Where(meeting => meeting.HasMinutes && meeting.StartUtc is not null)
            .Select(meeting => DateOnly.FromDateTime(meeting.StartUtc!.Value.ToLocalTime().DateTime)),
        ViewModel.Persons.Count(person => person.Id != _webSelfId));

    private int MinutesCount() => ViewModel.Recordings.Count(row => row.Meeting?.HasMinutes == true);

    private IEnumerable<MilestoneMeeting> MilestoneMeetings() => ViewModel.Recordings
        .Where(row => row.Meeting?.StartUtc is not null)
        .Select(row => new MilestoneMeeting(row.Id, row.DisplayTitle, row.Meeting!.StartUtc!.Value.ToLocalTime().DateTime,
            row.Model.DurationMs ?? 0, row.Meeting.HasMinutes));

    internal void ApplyPipOutfit()
    {
        var color = Achievements.ColorOf(Achievements.Selected(_services.Paths.DataRoot));
        if (_floatingPip?.Avatar is not { } avatar) return;
        avatar.SetHeadsetColor((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
        avatar.SetCover(Achievements.SelectedCover(_services.Paths.DataRoot));
        _floatingPip.SetBirthday(_services.Pip.ReadBirthday());
    }
}
