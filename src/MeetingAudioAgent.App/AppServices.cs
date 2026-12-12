using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Assistant;
using MeetingAudioAgent.Core.Audio;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Settings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.TextProcessing;
using MeetingAudioAgent.Voice;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.App.Presentation;
using MeetingAudioAgent.Core.Domain;

namespace MeetingAudioAgent.App;

public sealed class AppServices : IAsyncDisposable
{
    public AppPaths Paths { get; }
    public AppSettings Settings { get; }
    public SettingsService SettingsService { get; }
    public IVoiceService Voice { get; }
    public AgentEngine Engine { get; }
    public ITextCompletionClient TextClient { get; }
    public ApiUsageStore Usage { get; }
    public MeetingMinutesCoordinator Meetings { get; }
    public FollowUpService FollowUps { get; }
    public CompanionService Companion { get; }
    internal PipLocalData Pip { get; }
    public ProfileService Profiles { get; }
    internal CalendarIntegration Calendar { get; }
    public RecordingCaptureController? Capture { get; }
    public bool IsReviewOnly { get; }
    private readonly IAsrClient _asr;
    internal IAsrClient Asr => _asr;
    public AppServices(AppPaths paths, AppSettings? settings = null, IAsrClient? asr = null, IVoiceService? voice = null,
        ITextCompletionClient? textClient = null, IMinutesGenerator? minutesGenerator = null, bool reviewOnly = false,
        TimeProvider? followUpClock = null, bool enableCapture = false, bool allowLegacyCaptureMigration = false,
        TimeProvider? companionClock = null, Func<bool>? isVoiceWorkReady = null,
        bool calendarOffline = false, bool enableCalendarScheduling = false)
    {
        IsReviewOnly = reviewOnly;
        Paths = paths; paths.EnsureDirectories(); SettingsService = new SettingsService(paths);
        Calendar = new(paths.DataRoot, calendarOffline, enableCalendarScheduling, reviewOnly: reviewOnly);
        Pip = new(paths.DataRoot);
        Settings = settings ?? SettingsService.Load();
        if (reviewOnly)
        {
            Settings.InputDirectories = [];
            Settings.AutoProcessNewRecordings = Settings.AutoGenerateMinutes = false;
            if (SettingsService.HasApiKey || SettingsService.HasTextApiKey)
                throw new InvalidOperationException("离线预览必须使用不含密钥的资料副本。");
        }
        Voice = voice ?? new LocalVoiceService(paths, Settings);
        _asr = reviewOnly ? new OfflineAsrClient() : asr ?? new DashScopeClient(Settings, SettingsService);
        Engine = new AgentEngine(paths, Settings, new SqliteRepository(paths), new AudioService(paths, Settings), _asr, Voice,
            enableHistoricalVoiceBackfill: !reviewOnly, recordingSpeechDetector: new LocalRecordingSpeechDetector(paths, Settings),
            maintainRecordingRetention: !reviewOnly, isVoiceWorkIdle: () => (isVoiceWorkReady?.Invoke() ?? true)
                && Capture?.Current is not ({ IsStarting: true } or { IsRecording: true } or { IsSaving: true } or { HasMeetingAudio: true }),
            useCaptureExportRoot: !reviewOnly);
        if (reviewOnly) Engine.Pause();
        Usage = new ApiUsageStore(paths);
        TextClient = reviewOnly ? new OfflineTextClient() : textClient ?? new TextCompletionClient(Settings, SettingsService, usageStore: Usage);
        Meetings = new MeetingMinutesCoordinator(paths, Settings, Engine, SettingsService,
            reviewOnly ? new MinutesGenerator(TextClient, Settings) : minutesGenerator ?? new MinutesGenerator(TextClient, Settings),
            timeProvider: companionClock, archiveMinutes: !reviewOnly, backfillTitles: !reviewOnly,
            enableAutomaticDayDigest: !reviewOnly, refreshTranscriptExports: !reviewOnly);
        FollowUps = new FollowUpService(paths, Meetings, Voice, reviewOnly, followUpClock, Settings.MeetingsTimeZoneId);
        Companion = new CompanionService(paths, Meetings, FollowUps, reviewOnly, companionClock, Engine);
        Profiles = new ProfileService(paths, Meetings, Engine, FollowUps, Voice, reviewOnly);
        if (enableCapture && !reviewOnly)
        {
            var preferences = new CapturePreferences(paths, Settings);
            Capture = new RecordingCaptureController(
                () =>
                {
                    var options = preferences.Load();
                    ApplySpeakerOptions(options);
                    return options;
                },
                options =>
                {
                    preferences.Save(options);
                    ApplySpeakerOptions(options);
                },
                async (recording, ct) => { return Engine.GetRecordingVisibility(await Engine.RegisterCapturedRecordingAsync(
                    new CapturedAudio(recording.Id, recording.FilePath, recording.ArchiveRoot, recording.Title,
                        recording.StartedAt, recording.EndedAt, recording.Duration, recording.Interrupted)
                    {
                        DingTalkSpeakerSamples = recording.DingTalkSpeakerSamples
                    }, ct)) == RecordingVisibility.Library; },
                Path.Combine(paths.DataRoot, "capture"), allowLegacyCaptureMigration)
                { ArchiveLocation = () => Settings.OutputDirectory };
        }
    }
    private void ApplySpeakerOptions(RecordingCaptureOptions options)
    {
        Engine.SetDingTalkSpeakerLabelsEnabled(options.MeetingPageSpeakerLabelsEnabled);
        Engine.SetMeetingPageSpeakerLabelsEnabled(options.MeetingPageSpeakerLabelsEnabled);
        Engine.SetMeetingPageSpeakerLearningEnabled(options.LearnVoiceFromMeetingPage && options.MeetingPageSpeakerLabelsEnabled,
            options.WriteMeetingPageVoices);
    }

    public async ValueTask DisposeAsync()
    {
        Calendar.Dispose();
        try
        {
            try { await Engine.StopScansAsync(); }
            finally { if (Capture is not null) await Capture.DisposeAsync(); }
        }
        finally
        {
            await Meetings.DisposeAsync();
            await Engine.DisposeAsync(); if (Voice is IDisposable disposableVoice) disposableVoice.Dispose();
            if (_asr is IDisposable disposable) disposable.Dispose();
            if (TextClient is IDisposable disposableText) disposableText.Dispose();
        }
    }
}
