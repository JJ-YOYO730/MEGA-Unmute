using MeetingAudioAgent.Core.Domain;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.Core.Storage;

public sealed partial class SqliteRepository
{
    // The caller holds the recording mutation transaction, so a changed owner and its inherited
    // lines become visible together. The displayed speaker number and raw per-chunk ASR IDs
    // are not globally unique; only a persisted meeting group can bridge chunks.
    internal static bool RefreshGroupInheritance(SqliteConnection connection, SqliteTransaction transaction, Guid recordingId)
    {
        var rows = ReadRecordingRows<Utterance>(connection, transaction, "utterances", recordingId);
        var changed = false;
        foreach (var group in rows.GroupBy(line => line.MeetingSpeakerKey, StringComparer.Ordinal))
        {
            if (!group.Any(line => line.IsOverlapping || line.GroupInheritedPersonId.HasValue)) continue;
            var owner = string.IsNullOrWhiteSpace(group.Key) ? null : ResolveGroupOwner(group);
            foreach (var line in group)
            {
                var inherited = line.IsOverlapping && line.ManualPersonId is null && line.SuggestedPersonId is null
                    && line.IdentitySource is IdentitySource.Unknown or IdentitySource.GroupInherited
                    && !line.IsLocked && !line.ExplicitlyClearedIdentity
                    && line.RejectedVoicePersonIds is not { Count: > 0 } ? owner : null;
                var source = inherited.HasValue ? IdentitySource.GroupInherited : line.IdentitySource;
                if (source == IdentitySource.GroupInherited && !inherited.HasValue)
                    source = IdentitySource.Unknown;
                if (inherited == line.GroupInheritedPersonId && source == line.IdentitySource) continue;
                SaveUtterance(connection, transaction, line with { GroupInheritedPersonId = inherited, IdentitySource = source });
                changed = true;
            }
        }
        return changed;
    }

    private static Guid? ResolveGroupOwner(IEnumerable<Utterance> lines)
    {
        Guid? owner = null;
        foreach (var line in lines)
        {
            if (line.ExplicitlyClearedIdentity) continue;
            if (line.MeetingMatchedPersonId is { } matched && line.RejectedVoicePersonIds?.Contains(matched) != true)
            {
                if (owner.HasValue && owner != matched) return null;
                owner = matched;
            }
            Guid? evidence = line.ManualPersonId;
            if (evidence.HasValue && line.VoiceConfirmationBasis == "manual-clip") continue;
            if (!evidence.HasValue && !line.IsOverlapping && !line.VoiceRecheckPending
                && line.IdentitySource == IdentitySource.Suggested && line.SuggestedPersonId is { } direct
                && line.RejectedVoicePersonIds?.Contains(direct) != true)
                evidence = direct;
            if (!evidence.HasValue) continue;
            if (owner.HasValue && owner != evidence) return null;
            owner = evidence;
        }
        return owner;
    }
}
