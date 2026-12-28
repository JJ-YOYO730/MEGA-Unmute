using System.Collections.Concurrent;
using System.Security.Cryptography;
using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Meetings;

public sealed partial class MeetingMinutesCoordinator
{
    private sealed record GlossaryMatch(string Input, string DictionaryHash, string? Terms, string? Error);
    private readonly ConcurrentDictionary<Guid, GlossaryMatch> glossaryMatches = new();

    // Summary rows omit transcript lines. Only read them on a cache miss for a nonempty glossary.
    // Never include an unrelated entry or the permission to split in the identity of a meeting.
    private TextApiConfiguration MeetingConfiguration(StoredMeeting meeting, TextApiConfiguration configuration)
    {
        if (configuration.MinutesGlossary is not { } glossary) return configuration;
        var dictionary = Fingerprint(glossary);
        if (glossaryMatches.TryGetValue(meeting.Id, out var match) && match.Input == meeting.Source.InputVersion
            && match.DictionaryHash == dictionary)
            return configuration with { MinutesGlossary = match.Terms, MinutesGlossaryError = match.Error };
        var source = meeting.Source.Lines is not null ? meeting.Source : repository.GetMeeting(meeting.Id)?.Source;
        if (source?.Lines is null || source.InputVersion != meeting.Source.InputVersion)
            return configuration with { MinutesGlossary = null };
        var scoped = MeetingGlossary.Effective(configuration, source.Lines);
        glossaryMatches[meeting.Id] = new(source.InputVersion, dictionary, scoped.MinutesGlossary, scoped.MinutesGlossaryError);
        return scoped;
    }

    private static string MeetingConfigurationVersion(TextApiConfiguration scoped) =>
        Fingerprint(scoped with { EnableLongMeetingSplit = false });

    private bool UsesSavedCredential => generator is MinutesGenerator { UsesSavedTextService: true };

    private Guid? CaptureCredential(string baseUrl)
    {
        if (!UsesSavedCredential) return null;
        return TextServiceHistory.SavedBinding(credentials, baseUrl, create: true)
            ?? throw new InvalidOperationException("请先核对文字服务的地址、模型和独立 API 密钥。");
    }

    private bool CredentialMatches(MinutesJob job, string baseUrl) => !UsesSavedCredential ||
        job.CredentialBinding is { } expected && TextServiceHistory.SavedBinding(credentials, baseUrl) == expected;

    // Even two as-yet-unused keys must yield different review tokens. Use the randomized
    // encrypted credential file only for the transient confirmation, never the clear secret.
    private string? ReviewCredentialRevision()
    {
        if (!UsesSavedCredential) return null;
        try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(credentials.Paths.TextCredentialPath))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
