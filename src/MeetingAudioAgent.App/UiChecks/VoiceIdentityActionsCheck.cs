using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using Microsoft.Data.Sqlite;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;

namespace MeetingAudioAgent.App;

internal sealed class VoiceIdentityActionsCheck(MainWindow window, AppServices services, string folder)
{
    private readonly List<Check> checks = [];
    private sealed record Check(string Name, bool Pass, object? Detail = null);

    internal static async Task<bool> RunAsync(MainWindow window, AppServices services, string folder)
    {
        Directory.CreateDirectory(folder);
        var check = new VoiceIdentityActionsCheck(window, services, folder);
        try { await check.RunAsync(); }
        catch (Exception ex) { check.checks.Add(new("runner", false, ex.ToString())); }
        var success = check.checks.All(result => result.Pass);
        await File.WriteAllTextAsync(Path.Combine(folder, "ui-actions-voice-identity.json"), JsonSerializer.Serialize(new
        {
            success, version = typeof(App).Assembly.GetName().Version?.ToString(),
            fixture = "Synthetic enrollment audio, deterministic cached vectors, and missing target WAVs",
            externalModelRequests = 0, results = check.checks
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return success;
    }

    private async Task RunAsync()
    {
        Require(!services.IsReviewOnly && !services.SettingsService.HasApiKey && !services.SettingsService.HasTextApiKey
            && !services.Settings.AutoGenerateMinutes && !services.Settings.AutoProcessNewRecordings
            && File.Exists(Path.Combine(services.Paths.DataRoot, "fixture-media", "synthetic-silence.wav")),
            "Voice identity checks require an isolated writable synthetic profile.");
        var scenario = await VoiceIdentityFixture.SeedAsync(services);
        var target = scenario.Target;
        var id = target[0].RecordingId;
        async Task<Utterance[]> ReadTargetAsync() => (await services.Engine.GetTranscriptAsync(id)).Utterances.ToArray();
        var before = await ReadTargetAsync();
        Require(before.All(line => line.PersonId is null) && scenario.ArchivedChunks.All(chunk => !File.Exists(chunk.WavPath)),
            "Target scopes must start unidentified and their audio must be unavailable.");
        var sampleCount = (await services.Voice.GetSamplesAsync(scenario.Self.Id)).Count;
        var saved = await ConfirmFromSpeakerReviewAsync(scenario, sampleCount);
        Record("mark-enrolls-confirmed-sample",
            saved.Count == sampleCount + 1 && saved.Any(sample => sample.RecordingId == scenario.Training.RecordingId));

        var after = await UntilAsync(ReadTargetAsync, lines => lines.Any(line => line.Id == target[0].Id && line.PersonId == scenario.Self.Id)
            && lines.Count(line => line.AdvisoryPersonId == scenario.Candidate.Id) == 5, "automatic cross-meeting reuse of cached vectors");
        Utterance Line(int index) => after.Single(line => line.Id == target[index].Id);
        Record("mark-rematches-archived-meeting-from-cache", Line(0).IdentitySource != IdentitySource.Manual
            && scenario.ArchivedChunks.All(chunk => !File.Exists(chunk.WavPath)));
        Record("advisory-is-unconfirmed", after.Where(line => line.AdvisoryPersonId == scenario.Candidate.Id).All(line => line.PersonId is null));
        Record("whole-meeting-numbering-merges-two-chunks", Line(4).RawSpeakerId == "27" && Line(5).RawSpeakerId == "32"
            && Line(4).MeetingSpeakerNumber is > 0 && Line(4).MeetingSpeakerNumber == Line(5).MeetingSpeakerNumber);

        services.Companion.SaveSettings(new()
        {
            AfterMeeting = new(false, 3), WrapUp = new(false, 1), Question = new(true, 3)
        });
        await GenerateMinutesAsync(id);
        await window.EvaluateCompanionAsync(isRecording: true);
        CompanionCard[] Questions() => services.Companion.ReadPending().Where(card => card.VoicePersonId == scenario.Candidate.Id).ToArray();
        var admitted = Questions();
        Record("daily-voice-question-admission-capped", admitted.Length == 3 && admitted.All(card => card.Kind == CompanionKind.Question
            && card.Evidence.Count == 1 && card.PresentedAtUtc is null)
            && window.ActiveCompanionCard is null, new { eligible = 5, cards = admitted.Length });
        var reserved = admitted.First(card => card.Evidence.All(line => line.UtteranceId != target[1].Id && line.UtteranceId != target[2].Id));
        await window.OpenCompanionCardAsync(reserved.Id);
        var visual = window.CompanionCardVisual ?? throw new InvalidOperationException("Voice question did not open.");
        var avatar = Descendants<Image>(visual).Single(image => AutomationProperties.GetAutomationId(image) == "CompanionPipAvatar");
        Record("voice-question-uses-pip-question", avatar.Source is BitmapImage icon
            && icon.UriSource.AbsoluteUri.EndsWith("/question-40.png", StringComparison.Ordinal));
        var reject = Descendants<Button>(visual).Single(button => Equals(button.Tag, "voice-no"));
        reject.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, reject));
        await UntilAsync(() => Task.FromResult(services.Companion.ReadCard(reserved.Id)),
            card => card?.State == CompanionCardState.Processed && window.ActiveCompanionCard is null, "card rejection persisted");
        await window.EvaluateCompanionAsync(isRecording: true);
        var remaining = Questions();
        var current = await ReadTargetAsync();
        Record("daily-cap-persists-after-decline", remaining.Length == 2 && remaining.All(card => admitted.Any(previous => previous.Id == card.Id))
            && current.Count(line => line.AdvisoryPersonId == scenario.Candidate.Id) == 4, new { pending = remaining.Length });
        DeleteFixtureCard(reserved.Id);
        var reopened = new CompanionService(services.Paths, services.Meetings, services.FollowUps, voiceEngine: services.Engine);
        await reopened.RefreshAsync();
        Record("daily-cap-persists-after-removing-card-and-reopening", reopened.ReadCard(reserved.Id) is null
            && reopened.ReadPending().Where(card => card.VoicePersonId == scenario.Candidate.Id)
                .Select(card => card.Id).ToHashSet().SetEquals(remaining.Select(card => card.Id)));

        await VoiceIdentityUiCheck.RunAsync(window, folder, id, target[1].Id, target[2].Id, target[4].Id, target[5].Id, target[0].Id);
        current = await ReadTargetAsync();
        Record("minutes-accept-persists-manual-person", current.Any(line => line.Id == target[1].Id && line.ManualPersonId == scenario.Candidate.Id
            && line.IdentitySource == IdentitySource.Manual && line.AdvisoryPersonId is null));
        Record("transcript-deny-keeps-speaker-unresolved", current.Any(line => line.Id == target[2].Id && line.PersonId is null && line.AdvisoryPersonId is null));
        var stale = await services.Engine.ResolveVoiceAdvisoryAsync(id, target[2].Id, scenario.Candidate.Id, accept: true);
        Record("stale-candidate-cannot-be-accepted-after-denial", !stale);
    }

    private async Task<IReadOnlyList<VoiceSampleInfo>> ConfirmFromSpeakerReviewAsync(
        VoiceIdentityFixture.Scenario scenario, int sampleCount)
    {
        services.Meetings.NotifySettingsChanged();
        await UntilAsync(() => services.Meetings.GetMeetingSummariesAsync(),
            meetings => meetings.Any(meeting => meeting.Id == scenario.Training.RecordingId), "synthetic meeting import");
        await window.OpenMeetingAsync(scenario.Training.RecordingId);
        var page = window.MinutesWeb ?? throw new InvalidOperationException("Voice review requires the WebView2 reader.");
        var preview = $"#speaker-review-list button[data-line-id='{scenario.Training.Id}']";
        await UntilAsync(() => page.IsShown ? page.EvalAsync($"document.querySelector(\"{preview}\")?.textContent === '试听 5 秒'")
            : Task.FromResult("false"), value => value == "true", "five-second speaker review card");
        var muted = AudioPreviewPlayer.MutedForDiagnostics;
        AudioPreviewPlayer.MutedForDiagnostics = true;
        try
        {
            await page.EvalAsync($"document.querySelector(\"{preview}\").click()");
            await UntilAsync(() => Task.FromResult(window.MinutesPlayerForDiagnostics.IsActive && !window.MinutesPlayerForDiagnostics.IsOpening
                && window.MinutesPlaybackEnd == 5000), active => active, "bounded, real-media speaker review playback");
            Record("speaker-review-plays-five-seconds", true);
            await page.EvalAsync($"document.querySelector(\"{preview}\").click()");
        }
        finally { AudioPreviewPlayer.MutedForDiagnostics = muted; }

        var peopleCount = (await services.Voice.GetPersonsAsync()).Count;
        var otherMeeting = scenario.Target[0].RecordingId;
        await page.EvalAsync("document.querySelector('.speaker-review-picker summary').click()");
        await UntilAsync(() => page.EvalAsync("document.querySelector('[data-speaker-review-noise]')?.textContent === '路人杂音（仅本场）'"),
            value => value == "true", "meeting-only noise choice beside person names");
        await page.EvalAsync("document.querySelector('[data-speaker-review-noise]').click()");
        var filtered = await UntilAsync(() => services.Engine.GetTranscriptAsync(scenario.Training.RecordingId),
            document => document.Utterances.All(line => line.Id != scenario.Training.Id)
                && document.Speakers.Any(speaker => speaker.IsExcluded && speaker.Name.StartsWith("路人杂音", StringComparison.Ordinal)),
            "speaker review noise is removed from the current transcript");
        await UntilAsync(() => page.EvalAsync("document.querySelector('#minutes-speaker-review').hidden"), value => value == "true",
            "noise card removed");
        Record("speaker-review-noise-is-local-and-does-not-enroll",
            (await services.Voice.GetPersonsAsync()).Count == peopleCount
            && (await services.Voice.GetSamplesAsync(scenario.Self.Id)).Count == sampleCount
            && await services.Engine.GetSpeakerExclusionVersionAsync(otherMeeting) is null
            && (await services.Engine.GetTranscriptAsync(otherMeeting)).Utterances.Any(line => line.Id == scenario.Target[0].Id));

        var noise = filtered.Speakers.Single(speaker => speaker.IsExcluded);
        await services.Engine.SetSpeakerExclusionAsync(scenario.Training.RecordingId, noise.Key, excluded: false);
        await window.OpenMeetingAsync(otherMeeting);
        await window.OpenMeetingAsync(scenario.Training.RecordingId);
        await UntilAsync(() => page.EvalAsync($"document.querySelector(\"{preview}\")?.textContent === '试听 5 秒'"),
            value => value == "true", "restored noise is available for normal speaker naming");
        Record("speaker-review-noise-can-be-restored", true);
        await page.EvalAsync("document.querySelector('.speaker-review-picker summary').click()");
        await page.CaptureAsync(Path.Combine(folder, "speaker-review.png"));
        await page.EvalAsync($"document.querySelector(\"#speaker-review-list button[data-person-id='{scenario.Self.Id}']\").click()");
        var result = await UntilAsync(() => services.Voice.GetSamplesAsync(scenario.Self.Id), samples => samples.Count > sampleCount,
            "voice review name choice saves a local voice sample");
        await UntilAsync(() => page.EvalAsync("document.querySelector('#minutes-speaker-review').hidden"), value => value == "true", "resolved card removed");
        Record("speaker-review-choice-removes-confirmed-card", true);
        return result;
    }

    private void DeleteFixtureCard(string id)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(services.Paths.DataRoot, "assistant.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        // Permanent meeting deletion removes its cards. The separate daily allowance must survive.
        command.CommandText = "DELETE FROM companion_cards WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        Require(command.ExecuteNonQuery() == 1, "The resolved fixture card was not removed.");
    }

    private async Task GenerateMinutesAsync(Guid id)
    {
        const string endpoint = "https://voice-identity-fixture.invalid/v1";
        var oldUrl = services.Settings.TextApiBaseUrl;
        var oldModel = services.Settings.TextApiModel;
        try
        {
            services.Settings.TextApiBaseUrl = endpoint;
            services.Settings.TextApiModel = "voice-identity-fixture";
            services.SettingsService.SaveTextApiKey("voice-identity-fixture-never-sent", endpoint);
            await services.Meetings.QueueMeetingAsync(id);
            await UntilAsync(async () =>
            {
                var detail = await services.Meetings.GetMeetingAsync(id);
                if (detail.Status is MinutesJobState.Failed or MinutesJobState.Uncertain)
                    throw new InvalidOperationException(detail.Meeting.Error ?? "Synthetic identity minutes failed.");
                return detail.CurrentVersion;
            }, version => version is not null, "voice fixture minutes generation");
        }
        finally
        {
            services.SettingsService.DeleteTextApiKey();
            services.Settings.TextApiBaseUrl = oldUrl;
            services.Settings.TextApiModel = oldModel;
        }
    }

    private void Record(string name, bool pass, object? detail = null) => checks.Add(new(name, pass, detail));
    private static void Require(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    private static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> matches, string expected)
    {
        var started = Stopwatch.StartNew();
        do
        {
            var value = await read();
            if (matches(value)) return value;
            await Task.Delay(100);
        } while (started.Elapsed < TimeSpan.FromSeconds(25));
        throw new TimeoutException("Timed out waiting for " + expected);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(root, index))) yield return child;
    }
}
