using System.Globalization;
using System.Text.Json;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    private readonly bool enableAutomaticDayDigest;
    private readonly TimeSpan dayDigestInterval;

    private DayGenerationInput GetDayGenerationInput(DateOnly day, string zone)
    {
        var meetings = VisibleStoredMeetings();
        return CreateDayGenerationInput(day, zone, BuildDayInput(day, zone, meetings), meetings);
    }

    private static DayGenerationInput CreateDayGenerationInput(DateOnly day, string zone, IReadOnlyList<DayMeetingInput> input,
        IReadOnlyList<StoredMeeting> meetings)
    {
        var ids = input.Select(meeting => meeting.MeetingId).ToHashSet();
        return new(day, zone, input, meetings.Where(meeting => ids.Contains(meeting.Id))
            .ToDictionary(meeting => meeting.Id, meeting => meeting.Source.SpeakerExclusionVersion));
    }

    private static string DayInputVersion(DayGenerationInput input) => Fingerprint(new
    {
        input.Day,
        input.Zone,
        meetings = input.Meetings.Select(MinutesGenerator.PrepareDayMeeting).OfType<DayMeetingInput>().Select(meeting => new
        {
            content = MinutesGenerator.DayMeetingNode(meeting),
            exclusionVersion = input.ExclusionVersions?.GetValueOrDefault(meeting.MeetingId)
        }).ToArray()
    });

    private static IReadOnlyDictionary<Guid, string?> GetDaySourceVersions(DayGenerationInput input) =>
        input.Meetings.ToDictionary(meeting => meeting.MeetingId, meeting => input.ExclusionVersions?.GetValueOrDefault(meeting.MeetingId));

    private static (string Version, IReadOnlyDictionary<Guid, string?>? Sources)? MigrateDayInput(MinutesJob job)
    {
        try
        {
            if (JsonSerializer.Deserialize<DayGenerationInput>(job.InputJson) is { Meetings: not null } input)
                return (DayInputVersion(input), GetDaySourceVersions(input));
        }
        catch (JsonException) { }
        catch (GenerationFailureException) { }
        catch (ArgumentException) { }
        return null;
    }

    private static bool CanPresentDay(StoredDay stored, string currentVersion, DayGenerationInput input)
    {
        if (stored.InputVersion == currentVersion) return true;
        // Old highlights can stay while additions or ordinary edits await the next update.
        // Retired/excluded source material, however, cannot be shown in a previous digest.
        return stored.SourceExclusionVersions is { Count: > 0 } previous && input.ExclusionVersions is { } current
            && previous.All(source => current.TryGetValue(source.Key, out var version) && version == source.Value);
    }

    private void MarkDayDigestChanged(DateOnly? day)
    {
        if (!enableAutomaticDayDigest || day is not { } date) return;
        var zone = Zone;
        var key = DayKey(date, zone);
        var input = GetDayGenerationInput(date, zone);
        if (input.Meetings.Count == 0 || repository.GetDay(key)?.InputVersion == DayInputVersion(input))
        {
            repository.ClearPendingDayDigest(key);
            return;
        }
        var now = clock.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, MeetingTime.GetTimeZone(zone));
        var due = dayDigestInterval > TimeSpan.Zero
            ? now.AddTicks(dayDigestInterval.Ticks - local.TimeOfDay.Ticks % dayDigestInterval.Ticks)
            : now;
        repository.MarkDayDigestPending(key, due.UtcTicks);
    }

    private bool ProcessPendingDayDigests(CancellationToken ct)
    {
        if (!enableAutomaticDayDigest || !credentials.HasTextApiKey) return false;
        var zone = Zone;
        var changed = false;
        foreach (var key in repository.GetDueDayDigests(clock.GetUtcNow().UtcTicks))
        {
            ct.ThrowIfCancellationRequested();
            var delimiter = key.LastIndexOf('|');
            if (delimiter >= 0 && key[..delimiter] == zone &&
                DateOnly.TryParseExact(key[(delimiter + 1)..], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                if (repository.HasActiveDayDigest(key)) continue;
                ScheduleDayDigest(day, zone);
            }
            repository.ClearPendingDayDigest(key);
            changed = true;
        }
        return changed;
    }

    private void ScheduleDayDigest(DateOnly day, string zone, bool explicitRetry = false)
    {
        if (!credentials.HasTextApiKey)
        {
            if (explicitRetry) throw new InvalidOperationException("请先在设置中配置会议纪要服务和 API 密钥。");
            return;
        }
        var input = GetDayGenerationInput(day, zone);
        if (input.Meetings.Count == 0)
        {
            if (explicitRetry) throw new InvalidOperationException("当天没有可用于整理重点的会议纪要。");
            return;
        }
        var inputVersion = DayInputVersion(input);
        var key = DayKey(day, zone);
        if (!explicitRetry && repository.GetDay(key)?.InputVersion == inputVersion) return;
        if (repository.HasActiveDayDigest(key)) return;
        var configuration = Configuration;
        var configurationVersion = Fingerprint(configuration);
        var latest = repository.FindDayJob(key, inputVersion, configurationVersion, generator.TemplateVersion);
        if (latest is not null && (!explicitRetry || latest.State != MinutesJobState.Completed))
        {
            if (latest.State == MinutesJobState.Completed) repository.RestoreDayVersion(latest.Id);
            else if (latest.State == MinutesJobState.NotRequested || explicitRetry) repository.RetryJob(latest.Id);
            return;
        }
        var jobKey = "day|" + key + "|" + inputVersion + "|" + configurationVersion + "|" + generator.TemplateVersion;
        if (latest is not null) jobKey += "|refresh|" + latest.Id.ToString("N");
        repository.EnsureJob(new(Guid.NewGuid(), MinutesJobKind.Day, key, jobKey,
            MinutesJobState.Queued, inputVersion, configurationVersion, generator.TemplateVersion,
            JsonSerializer.Serialize(input), JsonSerializer.Serialize(configuration), clock.GetUtcNow())
        { DayFingerprintVersion = 1 });
    }

    public async Task RetryDayAsync(DateOnly day, CancellationToken ct = default)
    {
        EnsureInitialized();
        await operations.WaitAsync(ct);
        try { ScheduleDayDigest(day, Zone, explicitRetry: true); }
        finally { operations.Release(); }
        RaiseChanged();
        Wake();
    }

    private bool IsCurrentDayInput(MinutesJob job, DayGenerationInput input) => input.Zone == Zone
        && job.ConfigurationVersion == ConfigurationVersion && job.TemplateVersion == generator.TemplateVersion
        && job.InputVersion == DayInputVersion(GetDayGenerationInput(input.Day, input.Zone));
}
