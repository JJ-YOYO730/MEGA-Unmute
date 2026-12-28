using System.Globalization;
using System.Text.Json;
using MeetingAudioAgent.Core.Meetings.Storage;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    private readonly bool enableAutomaticDayDigest;
    private readonly TimeSpan dayDigestInterval;
    // A meeting-only spelling or split preference never invalidates or expands a day request.
    private TextApiConfiguration DayConfiguration => ForDay(Configuration);
    private string DayConfigurationVersion => Fingerprint(DayConfiguration);

    private DayGenerationInput GetDayGenerationInput(DateOnly day, string zone)
    {
        var meetings = VisibleDayMeetings(day, zone);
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

    private static TextApiConfiguration ForDay(TextApiConfiguration configuration) => configuration with
        { EnableLongMeetingSplit = false, MinutesGlossary = null, MinutesGlossaryError = null };

    private void MarkDayDigestChanged(DateOnly? day, TextApiConfiguration? source = null)
    {
        if (!enableAutomaticDayDigest || day is not { } date) return;
        var zone = Zone;
        var key = DayKey(date, zone);
        var input = GetDayGenerationInput(date, zone);
        var version = DayInputVersion(input);
        var stored = repository.GetDay(key);
        if (input.Meetings.Count == 0 || stored?.InputVersion == version)
        {
            repository.ClearPendingDayDigest(key);
            return;
        }
        if (repository.GetPendingDayDigest(key) is not null) return;
        // Settings notifications are not permission to rerun a failed or uncertain request.
        if (repository.FindDayJob(key, version) is { } prior)
        {
            if (prior.State == MinutesJobState.Completed) repository.RestoreDayVersion(prior.Id);
            return;
        }

        // A newly restored first version must neither buy another digest nor invalidate
        // an older queued request. Use the attempted input as well as the published one:
        // a failed/uncertain request may already include an earlier local restoration.
        if (input.Meetings.Any(m => m.RestoredLocally))
        {
            if (input.Meetings.All(m => m.RestoredLocally)) return;
            if (stored?.SourceExclusionVersions is { } published
                && OnlyLocalAdditions(input, published.Keys, stored.InputVersion)) return;
            if (repository.LatestDayAttempt(key) is { } attempted
                && MigrateDayInput(attempted) is { Sources: { } sources } previous
                && previous.Version == attempted.InputVersion
                && OnlyLocalAdditions(input, sources.Keys, attempted.InputVersion)) return;
        }

        var configuration = source is null ? DayConfiguration : ForDay(source);
        var binding = source?.CredentialBinding ?? (UsesSavedCredential
            ? TextServiceHistory.SavedBinding(credentials, configuration.BaseUrl) : null);
        var now = clock.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(now, MeetingTime.GetTimeZone(zone));
        var due = dayDigestInterval > TimeSpan.Zero
            ? now.AddTicks(dayDigestInterval.Ticks - local.TimeOfDay.Ticks % dayDigestInterval.Ticks)
            : now;
        repository.MarkDayDigestPending(key, due.UtcTicks,
            new(Guid.NewGuid(), Fingerprint(configuration), generator.TemplateVersion, binding));
    }

    private bool ProcessPendingDayDigests(CancellationToken ct)
    {
        if (!enableAutomaticDayDigest || !TextServiceReady) return false;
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
            else repository.ClearPendingDayDigest(key);
            changed = true;
        }
        return changed;
    }

    private DayRequestReview? ReviewDay(string key, string inputVersion, MinutesJob? latest, PendingDayContext? pending,
        TextApiConfiguration configuration)
    {
        if (latest is { State: MinutesJobState.Queued or MinutesJobState.Generating or MinutesJobState.Completed }) return null;
        if (latest is null && pending is null) return null;
        var version = Fingerprint(configuration);
        var template = generator.TemplateVersion;
        var changed = latest is not null && (latest.State == MinutesJobState.NotRequested
            || latest.ConfigurationVersion != version || latest.TemplateVersion != template
            || !CredentialMatches(latest, configuration.BaseUrl));
        if (!changed && (pending is null || !pending.Held && pending.ConfigurationVersion == version
            && pending.TemplateVersion == template && (!UsesSavedCredential || pending.CredentialBinding is { } expected
                && TextServiceHistory.SavedBinding(credentials, configuration.BaseUrl) == expected))) return null;
        var destination = Uri.TryCreate(configuration.BaseUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps ? $"{uri.Authority} · {configuration.Model}" : "尚未配置文字服务";
        var reviewKey = Fingerprint(new
        {
            key, inputVersion, version, template, pendingId = pending?.Id, attempt = latest?.AttemptKey,
            state = latest?.State, credential = ReviewCredentialRevision()
        });
        return new(destination, reviewKey, latest?.State == MinutesJobState.Uncertain);
    }

    private static DayGenerationInput PendingDayInput(DayGenerationInput input, Guid requestId)
    {
        if (!input.Meetings.Any(m => m.RestoredLocally && m.RestoredDuringDayRequest == requestId)) return input;
        var retained = input.Meetings.Where(m => !m.RestoredLocally || m.RestoredDuringDayRequest != requestId).ToArray();
        var ids = retained.Select(m => m.MeetingId).ToHashSet();
        return input with
        {
            Meetings = retained,
            ExclusionVersions = input.ExclusionVersions?.Where(item => ids.Contains(item.Key))
                .ToDictionary(item => item.Key, item => item.Value)
        };
    }

    private void ScheduleDayDigest(DateOnly day, string zone, bool explicitRetry = false, string? reviewKey = null,
        DayDashboard? displayed = null)
    {
        if (!TextServiceReady)
        {
            if (explicitRetry) throw new InvalidOperationException("请先在设置中配置会议纪要服务和 API 密钥。");
            return;
        }
        var key = DayKey(day, zone);
        var pending = repository.GetPendingDayDigest(key);
        if (!explicitRetry && pending is null) return;
        var input = GetDayGenerationInput(day, zone);
        if (!explicitRetry) input = PendingDayInput(input, pending!.Id);
        if (input.Meetings.Count == 0)
        {
            if (explicitRetry) throw new InvalidOperationException("当天没有可用于整理重点的会议纪要。");
            repository.ClearPendingDayDigest(key);
            return;
        }
        var inputVersion = DayInputVersion(input);
        var latest = repository.FindDayJob(key, inputVersion);
        if (!explicitRetry && (latest is not null || repository.GetDay(key)?.InputVersion == inputVersion))
        {
            if (latest?.State == MinutesJobState.Completed) repository.RestoreDayVersion(latest.Id);
            repository.ClearPendingDayDigest(key);
            return;
        }
        if (repository.HasActiveDayDigest(key)) return;
        var configuration = DayConfiguration;
        var configurationVersion = Fingerprint(configuration);
        var review = ReviewDay(key, inputVersion, latest, pending, configuration);
        const string changed = "当日内容、整理状态或文字服务已改变，请核对当前服务后重新整理。";
        if (displayed is not null && (displayed.Status != latest?.State || displayed.RetryAttempt != latest?.AttemptKey
            || displayed.TimeZoneId != zone)) throw new InvalidOperationException(changed);
        if (review?.ReviewKey != reviewKey)
        {
            if (explicitRetry) throw new InvalidOperationException(changed);
            repository.HoldPendingDayDigest(key, pending!);
            return;
        }

        if (latest is { State: MinutesJobState.Failed or MinutesJobState.Uncertain } && review is null)
        {
            // An explicit same-account retry retains already saved steps.
            repository.RetryJob(latest.Id);
        }
        else
        {
            var binding = explicitRetry ? CaptureCredential(configuration.BaseUrl) : pending!.CredentialBinding;
            if (configuration != DayConfiguration || zone != Zone
                || UsesSavedCredential && (binding is null || TextServiceHistory.SavedBinding(credentials, configuration.BaseUrl) != binding)
                || reviewKey != ReviewDay(key, inputVersion, latest, pending, configuration)?.ReviewKey)
            {
                if (explicitRetry) throw new InvalidOperationException(changed);
                repository.HoldPendingDayDigest(key, pending!);
                return;
            }
            var id = Guid.NewGuid();
            var jobKey = "day|" + key + "|" + inputVersion + "|" + configurationVersion + "|" + generator.TemplateVersion;
            if (review is not null) jobKey += "|review|" + id.ToString("N");
            else if (latest is not null) jobKey += "|refresh|" + latest.Id.ToString("N");
            repository.EnsureJob(new(id, MinutesJobKind.Day, key, jobKey,
                MinutesJobState.Queued, inputVersion, configurationVersion, generator.TemplateVersion,
                JsonSerializer.Serialize(input), JsonSerializer.Serialize(configuration), clock.GetUtcNow())
            { DayFingerprintVersion = 1, CredentialBinding = binding });
        }
        repository.ClearPendingDayDigest(key);
    }

    public Task RetryDayAsync(DateOnly day, CancellationToken ct = default) => QueueDayAsync(day, null, ct);

    internal Task QueueReviewedDayAsync(DateOnly day, string reviewKey, CancellationToken ct = default) =>
        QueueDayAsync(day, reviewKey, ct);

    internal Task RetryDisplayedDayAsync(DayDashboard displayed, CancellationToken ct = default) =>
        QueueDayAsync(displayed.Day, null, ct, displayed);

    private async Task QueueDayAsync(DateOnly day, string? reviewKey, CancellationToken ct, DayDashboard? displayed = null)
    {
        EnsureInitialized();
        var configuration = DayConfiguration;
        var credential = ReviewCredentialRevision();
        var zone = Zone;
        await operations.WaitAsync(ct);
        try
        {
            if (configuration != DayConfiguration || credential != ReviewCredentialRevision() || zone != Zone)
                throw new InvalidOperationException("文字服务或时区已改变，请重新核对。");
            ScheduleDayDigest(day, zone, explicitRetry: true, reviewKey: reviewKey, displayed: displayed);
        }
        finally { operations.Release(); }
        RaiseChanged();
        Wake();
    }

    private static bool OnlyLocalAdditions(DayGenerationInput current, IEnumerable<Guid> previousIds, string version)
    {
        var ids = previousIds.ToHashSet();
        if (ids.Count >= current.Meetings.Count) return false;
        var previous = current.Meetings.Where(m => !m.RestoredLocally || ids.Contains(m.MeetingId)).ToArray();
        return previous.Length == ids.Count && previous.All(m => ids.Contains(m.MeetingId))
            && version == DayInputVersion(current with { Meetings = previous });
    }

    private bool IsCurrentDayInput(MinutesJob job, DayGenerationInput input)
    {
        if (input.Zone != Zone || job.ConfigurationVersion != DayConfigurationVersion
            || job.TemplateVersion != generator.TemplateVersion) return false;
        var current = GetDayGenerationInput(input.Day, input.Zone);
        return job.InputVersion == DayInputVersion(current)
            || (current.Meetings.Any(m => m.RestoredLocally)
                && OnlyLocalAdditions(current, input.Meetings.Select(m => m.MeetingId), job.InputVersion));
    }
}
