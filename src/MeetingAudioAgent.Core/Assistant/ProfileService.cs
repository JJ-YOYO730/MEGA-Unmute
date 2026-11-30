using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.Core.Assistant;

public sealed class ProfileService
{
    private const ProfileSources AllSources = ProfileSources.Minutes | ProfileSources.Transcript | ProfileSources.Calendar | ProfileSources.Manual;
    private readonly ProfileRepository repository;
    private readonly Func<CancellationToken, Task<ProfileIdentity?>> getIdentity;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ProfileMinutes>>> getMinutes;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<ProfileTranscript>>> getTranscripts;
    private readonly Func<Guid, IReadOnlyList<ProfileCalendarEvent>> getCalendar;
    private readonly TimeProvider clock;
    private readonly bool readOnly;
    private readonly SemaphoreSlim focusGate = new(1, 1);
    private FocusCache? focusCache;

    public ProfileService(AppPaths paths, MeetingMinutesCoordinator meetings, AgentEngine engine, FollowUpService followUps,
        IVoiceService voice, bool readOnly = false)
        : this(paths, ResolveIdentity(followUps, voice), meetings.GetProfileMinutesAsync,
            ReadTranscripts(paths, engine), followUps.ReadProfileCalendar, readOnly) { }

    internal ProfileService(AppPaths paths, Func<CancellationToken, Task<ProfileIdentity?>> getIdentity,
        Func<CancellationToken, Task<IReadOnlyList<ProfileMinutes>>> getMinutes,
        Func<string, CancellationToken, Task<IReadOnlyList<ProfileTranscript>>> getTranscripts,
        Func<Guid, IReadOnlyList<ProfileCalendarEvent>> getCalendar, bool readOnly = false, TimeProvider? clock = null)
    {
        repository = new(Path.Combine(paths.DataRoot, "profile.db"), readOnly);
        this.getIdentity = getIdentity;
        this.getMinutes = getMinutes;
        this.getTranscripts = getTranscripts;
        this.getCalendar = getCalendar;
        this.readOnly = readOnly;
        this.clock = clock ?? TimeProvider.System;
    }

    public async Task<ProfileOverview> GetAsync(CancellationToken ct = default)
    {
        var self = await getIdentity(ct).ConfigureAwait(false);
        if (self is null) return new(null, null, "Asia/Shanghai", ProfileSources.None, []);
        return await ReadAsync(self, repository.Read(self.PersonId), includeCalendar: true, ct).ConfigureAwait(false);
    }

    public async Task<PersonalMinutesFocus> GetMinutesFocusAsync(CancellationToken ct = default)
    {
        await focusGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var self = await getIdentity(ct).ConfigureAwait(false);
            if (self is null)
            {
                focusCache = null;
                return PersonalMinutesFocus.Empty;
            }
            var state = repository.Read(self.PersonId);
            var now = clock.GetUtcNow();
            if (focusCache is { } cached && cached.PersonId == self.PersonId && cached.Revision == state.Revision
                && cached.Sources == state.Sources && cached.TimeZoneId == self.TimeZoneId
                && now >= cached.ReadAt && now - cached.ReadAt < TimeSpan.FromSeconds(45))
            {
                await VerifyScopeAsync(self, state, ct).ConfigureAwait(false);
                return cached.Focus;
            }
            var overview = await ReadAsync(self, state, includeCalendar: false, ct).ConfigureAwait(false);
            var focus = PersonalMinutesFocus.FromProfile(overview);
            focusCache = new(self.PersonId, state.Revision, state.Sources, self.TimeZoneId, clock.GetUtcNow(), focus);
            return focus;
        }
        finally { focusGate.Release(); }
    }

    private async Task<ProfileOverview> ReadAsync(ProfileIdentity self, ProfileState state, bool includeCalendar, CancellationToken ct)
    {
        var entries = new List<ProfileEntry>();
        if (state.Sources.HasFlag(ProfileSources.Minutes))
        {
            await VerifyScopeAsync(self, state, ct).ConfigureAwait(false);
            entries.AddRange(ProfileEvidenceRules.FromMinutes(self, await getMinutes(ct).ConfigureAwait(false)));
        }
        if (state.Sources.HasFlag(ProfileSources.Transcript))
        {
            await VerifyScopeAsync(self, state, ct).ConfigureAwait(false);
            entries.AddRange(ProfileEvidenceRules.FromTranscript(self, await getTranscripts(self.TimeZoneId, ct).ConfigureAwait(false)));
        }
        if (includeCalendar && state.Sources.HasFlag(ProfileSources.Calendar))
        {
            await VerifyScopeAsync(self, state, ct).ConfigureAwait(false);
            entries.AddRange(ProfileEvidenceRules.FromCalendar(getCalendar(self.PersonId).Concat(state.Calendar)));
        }

        await VerifyScopeAsync(self, state, ct).ConfigureAwait(false);
        return new(self.PersonId, self.Name, self.TimeZoneId, state.Sources,
            ProfileEvidenceRules.Reconcile(entries, state, self.TimeZoneId)) { Revision = state.Revision };
    }

    private async Task VerifyScopeAsync(ProfileIdentity self, ProfileState state, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((await getIdentity(ct).ConfigureAwait(false))?.PersonId != self.PersonId || repository.Read(self.PersonId).Revision != state.Revision)
            throw new InvalidOperationException("档案身份或授权范围已变化，请重新读取。");
    }

    public async Task SaveSourcesAsync(Guid personId, ProfileSources sources, CancellationToken ct = default)
    {
        if ((sources & ~AllSources) != ProfileSources.None) throw new ArgumentOutOfRangeException(nameof(sources));
        await RequirePersonAsync(personId, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        repository.Change(personId, previous => previous with { Sources = sources });
    }

    public async Task AddManualAsync(Guid personId, ProfileSection section, string text, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(section) || section == ProfileSection.Schedule) throw new ArgumentOutOfRangeException(nameof(section));
        var value = RequiredText(text);
        await RequirePersonAsync(personId, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var record = new ProfileCorrection("manual:" + Guid.NewGuid().ToString("N"), section, value, clock.GetUtcNow(), []);
        repository.Change(personId, previous => previous.Sources.HasFlag(ProfileSources.Manual) ? previous with
        {
            Corrections = [.. previous.Corrections, record]
        } : throw new InvalidOperationException("请先允许使用手动补充。"));
    }

    public Task EditAsync(Guid personId, string entryId, string text, CancellationToken ct = default) =>
        ChangeEntryAsync(personId, entryId, RequiredText(text), ct);

    public Task DeleteAsync(Guid personId, string entryId, CancellationToken ct = default) =>
        ChangeEntryAsync(personId, entryId, null, ct);

    private async Task ChangeEntryAsync(Guid personId, string entryId, string? text, CancellationToken ct)
    {
        await RequirePersonAsync(personId, ct).ConfigureAwait(false);
        var profile = await GetAsync(ct).ConfigureAwait(false);
        if (profile.PersonId != personId || profile.Entries.FirstOrDefault(item => item.Id == entryId) is not { } entry)
            throw new InvalidOperationException("这条档案已变化，请刷新后重试。");
        var anchors = entry.Evidence.Where(item => item.Anchor.Length > 0).Select(item => ProfileEvidenceRules.AnchorFor(entry.Section, item)).ToArray();
        var correction = new ProfileCorrection(entryId, entry.Section, text, clock.GetUtcNow(), anchors);
        ct.ThrowIfCancellationRequested();
        repository.Change(personId, previous =>
        {
            if (previous.Revision != profile.Revision) throw new InvalidOperationException("档案已变化，请刷新后重试。");
            var saved = previous.Corrections.FirstOrDefault(item => item.Id == entryId);
            correction = correction with { Anchors = correction.Anchors.Concat(saved?.Anchors ?? []).Distinct(StringComparer.Ordinal).ToArray() };
            var kept = previous.Corrections.Where(item => item.Id != entryId
                && (item.Text is null || !item.Anchors.Intersect(correction.Anchors, StringComparer.Ordinal).Any())).ToArray();
            var calendar = text is null && entry.Status == ProfileEntryStatus.Planned
                ? previous.Calendar.Where(item => !anchors.Contains(ProfileSection.Schedule + ":calendar:" + item.Id, StringComparer.Ordinal)).ToArray()
                : previous.Calendar;
            var retain = text is not null || !entryId.StartsWith("manual:", StringComparison.Ordinal);
            return previous with { Corrections = retain ? [.. kept, correction] : kept, Calendar = calendar };
        });
    }

    public async Task<(int Imported, int Skipped)> ImportCalendarAsync(Guid personId, string path, CancellationToken ct = default)
    {
        var self = await RequirePersonAsync(personId, ct).ConfigureAwait(false);
        if (!repository.Read(personId).Sources.HasFlag(ProfileSources.Calendar)) throw new InvalidOperationException("请先允许使用日程。");
        var parsed = ProfileCalendarReader.Read(path, self.TimeZoneId, ct);
        if ((await getIdentity(ct).ConfigureAwait(false))?.PersonId != personId) throw new InvalidOperationException("档案身份已变化。");
        ct.ThrowIfCancellationRequested();
        var added = 0;
        repository.Change(personId, previous =>
        {
            if (!previous.Sources.HasFlag(ProfileSources.Calendar)) throw new InvalidOperationException("请先允许使用日程。");
            var removed = previous.Corrections.Where(item => item.Text is null).SelectMany(item => item.Anchors).ToHashSet(StringComparer.Ordinal);
            var active = parsed.Events.Where(item => !removed.Contains(ProfileSection.Schedule + ":calendar:" + item.Id)).ToArray();
            added = active.Length;
            return previous with { Calendar = active.Concat(previous.Calendar).DistinctBy(item => item.Id, StringComparer.Ordinal).ToArray() };
        });
        return (added, parsed.Skipped + parsed.Events.Count - added);
    }

    private async Task<ProfileIdentity> RequirePersonAsync(Guid personId, CancellationToken ct)
    {
        if (readOnly) throw new InvalidOperationException("离线预览中的档案只读。");
        if (await getIdentity(ct).ConfigureAwait(false) is not { } self || self.PersonId != personId)
            throw new InvalidOperationException("请确认当前本人的人物档案。");
        return self;
    }

    private static string RequiredText(string value) => value.Trim() is { Length: > 0 and <= 500 } text
        ? text : throw new ArgumentException("条目内容应为 1 至 500 字。");

    private static Func<CancellationToken, Task<ProfileIdentity?>> ResolveIdentity(FollowUpService service, IVoiceService voices) => async ct =>
    {
        ct.ThrowIfCancellationRequested();
        var settings = service.ReadProfileIdentity();
        if (settings.SelfPersonId is not { } id) return null;
        var people = (await voices.GetPersonsAsync(ct).ConfigureAwait(false)).ToDictionary(person => person.Id, person => person.Name);
        return people.TryGetValue(id, out var name) ? new(id, name, settings.TimeZoneId, people) : null;
    };

    private static Func<string, CancellationToken, Task<IReadOnlyList<ProfileTranscript>>> ReadTranscripts(AppPaths paths, AgentEngine engine) => async (zone, ct) =>
    {
        var metadata = new MeetingMinutesRepository(paths);
        var results = new List<ProfileTranscript>();
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var snapshot in await engine.GetMeetingSourceSnapshotsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            var recording = snapshot.Recording.Recording;
            if (recording.CombinedRecordingId is not null || snapshot.Recording.Utterances.Count == 0
                || recording.ContentHash is { Length: > 0 } hash && !hashes.Add(hash)) continue;
            if (!metadata.TryGetMeetingStartTime(recording.Id, out var time)) time = MeetingTime.FilenameStartUtc(recording.Name, zone);
            results.Add(new(recording.Id, recording.Name, time, snapshot.Recording.Utterances));
        }
        return results;
    };

    private sealed record FocusCache(Guid PersonId, long Revision, ProfileSources Sources, string TimeZoneId,
        DateTimeOffset ReadAt, PersonalMinutesFocus Focus);
}
