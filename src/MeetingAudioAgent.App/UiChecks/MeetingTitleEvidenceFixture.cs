using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Meetings;
using MeetingAudioAgent.Core.Storage;
using MeetingAudioAgent.Core.TextProcessing;
using Microsoft.Data.Sqlite;

namespace MeetingAudioAgent.App;

internal sealed record MeetingTitleEvidenceSample(Guid Id, string OriginalTitle, string Title, string? SourceLabel);
internal sealed record MeetingTitleEvidenceResult(IReadOnlyList<MeetingTitleEvidenceSample> Backfilled, Guid ManualId, Guid UnextractableId);

internal static class MeetingTitleEvidenceFixture
{
    private sealed record Spec(string? App, string RecordingName, string Heading, string? Topic = null, string? Manual = null);

    internal static async Task<MeetingTitleEvidenceResult> SeedAsync(AppServices services, string folder)
    {
        var wave = Path.Combine(services.Paths.DataRoot, "fixture-media", "synthetic-silence.wav");
        if (services.IsReviewOnly || !File.Exists(wave) || services.SettingsService.HasApiKey ||
            services.SettingsService.HasTextApiKey || services.Settings.AutoGenerateMinutes || services.Settings.AutoProcessNewRecordings)
            throw new InvalidOperationException("标题检查需要关掉自动处理、没有密钥的合成资料副本。");

        var offset = TimeSpan.FromHours(8);
        var day = new DateTimeOffset(DateTimeOffset.UtcNow.ToOffset(offset).Date, offset);
        var prefix = day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        Spec[] specs =
        [
            new("钉钉会议", prefix + "_095000_钉钉会议.wav", "春季看板复盘"),
            new("飞书会议", prefix + "_100000_飞书会议.wav", "飞书会议", "交付清单复核"),
            new("腾讯会议", prefix + "_101000_腾讯会议.wav", "通知规则评审"),
            new(null, prefix + "_102000_录音片段.wav", "接口联调走查"),
            new(null, prefix + "_103000_自动录音.wav", "会议纪要", "版本验证同步"),
            new("钉钉会议", prefix + "_104000_钉钉会议.wav", "交付安排讨论", Manual: "人工指定的交付名称"),
            new("飞书会议", prefix + "_105000_飞书会议.wav", "会议纪要")
        ];

        var audio = new SqliteRepository(services.Paths);
        var ids = new Guid[specs.Length];
        var root = Path.Combine(services.Paths.DataRoot, "title-fixture");
        var speaker = await services.Voice.CreatePersonAsync("林予青");
        for (var index = 0; index < specs.Length; index++)
        {
            var item = specs[index];
            var id = ids[index] = Guid.NewGuid();
            var chunkId = Guid.NewGuid();
            var start = day.AddHours(9).AddMinutes(50 + index * 10);
            audio.SaveRecording(new Recording(id, item.RecordingName, id.ToString("N"), wave, "title-fixture",
                RecordingState.Completed, DurationMs: 90_000)
            {
                Capture = item.App is { } app ? new(Path.Combine(root, id.ToString("N")), app, start, start.AddSeconds(90), false) : null
            });
            audio.SaveChunk(new Chunk(chunkId, id, 0, "title-fixture", wave, 0, 8_000 * 90, 8_000, id.ToString("N"), ChunkState.Completed));
            var line = new Utterance(Guid.NewGuid(), id, chunkId, 0, "我们按计划核对样例和分工。", null, "1", 500, 3000, 500, 3000);
            audio.SaveUtterances(index == 2 ? [line,
                new(Guid.NewGuid(), id, chunkId, 1, "下周核对接口清单。", null, "2", 4000, 6000, 4000, 6000),
                new(Guid.NewGuid(), id, chunkId, 2, "我来汇总评审意见。", null, "3", 7000, 9000, 7000, 9000,
                    ManualPersonId: speaker.Id, IdentitySource: IdentitySource.Manual, IsLocked: true)] : [line]);
        }
        services.Meetings.NotifySettingsChanged();
        var idsSet = ids.ToHashSet();
        for (var attempt = 0; ; attempt++)
        {
            var visible = await Task.Run(() => services.Meetings.GetMeetingSummariesAsync());
            if (visible.Count(row => idsSet.Contains(row.Id)) == ids.Length) break;
            if (attempt == 100) throw new InvalidOperationException("合成会议未登记到纪要库。");
            await Task.Delay(50);
        }

        var manualIndex = specs.Length - 2;
        var manual = (await services.Meetings.GetMeetingAsync(ids[manualIndex])).Meeting;
        await services.Meetings.SetMeetingMetadataAsync(manual.Id, specs[manualIndex].Manual!, manual.StartUtc, manual.EndUtc);
        var before = (await services.Meetings.GetMeetingSummariesAsync()).Where(item => idsSet.Contains(item.Id)).ToDictionary(item => item.Id);

        // Save genuine pre-0.18 records with adopted minutes but without title metadata.
        // The production backfill then handles these exactly as saved minutes from an upgrade.
        var configurationVersion = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(TextApiConfiguration.From(services.Settings)))));
        var templateVersion = new MinutesGenerator(services.TextClient, services.Settings).TemplateVersion;
        var versions = new List<MinutesVersion>();
        for (var index = 0; index < specs.Length; index++)
        {
            var source = (await services.Meetings.GetMeetingAsync(ids[index])).Source;
            versions.Add(new(Guid.NewGuid(), ids[index], day, source.InputVersion, configurationVersion, templateVersion, Artifact(specs[index], source)));
        }
        SaveLegacyVersions(services.Paths.MeetingsDatabasePath, versions);

        var count = await services.Meetings.BackfillMeetingTitlesAsync();
        var after = (await services.Meetings.GetMeetingSummariesAsync()).Where(item => idsSet.Contains(item.Id)).ToDictionary(item => item.Id);
        var result = new MeetingTitleEvidenceResult(ids.Take(manualIndex).Select(id =>
            new MeetingTitleEvidenceSample(id, before[id].Title, after[id].Title, after[id].SourceLabel)).ToArray(), ids[manualIndex], ids[^1]);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "title-backfill.json"), JsonSerializer.Serialize(new
        {
            syntheticData = true,
            count,
            cases = result.Backfilled,
            manualTitle = new { before = before[result.ManualId].Title, after = after[result.ManualId].Title },
            unextractable = new { before = before[result.UnextractableId].Title, after = after[result.UnextractableId].Title },
            externalRequests = 0
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        if (count != result.Backfilled.Count ||
            result.Backfilled.Where((row, index) => row.OriginalTitle == row.Title || row.Title != (specs[index].Topic ?? specs[index].Heading)
                || row.SourceLabel != specs[index].App).Any() ||
            after[result.ManualId].Title != specs[manualIndex].Manual || after[result.UnextractableId].Title != specs[^1].App)
            throw new InvalidOperationException("合成资料的标题回填结果与预期不符。");
        return result;
    }

    private static MinutesArtifact Artifact(Spec spec, MeetingTranscript source)
    {
        const string lead = "核对样例和分工，明确下一轮检查范围。";
        var title = spec.Heading;
        object[] topics = spec.Topic is { } topic ? [new
        {
            title = topic,
            groups = new[] { new { title = "", items = new[] { new { label = "", text = lead } } } }
        }] : [];
        var data = JsonSerializer.Serialize(new
        {
            title, date = "", meta = "", lead, topics, flow = (object?)null,
            board = new
            {
                title = "", summary = new[] { lead }, cardsTitle = "", cards = Array.Empty<object>(),
                tableTitle = "", columns = Array.Empty<string>(), rows = Array.Empty<object>()
            },
            chapters = Array.Empty<object>(), decisions = Array.Empty<object>(), actions = Array.Empty<object>(), quotes = Array.Empty<object>()
        });
        return ApprovedMinutesTemplate.Rebuild(data, source, new(title, lead, [], []));
    }

    private static void SaveLegacyVersions(string databasePath, IReadOnlyList<MinutesVersion> versions)
    {
        using var database = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = databasePath, Pooling = false, DefaultTimeout = 15 }.ToString());
        database.Open();
        using var transaction = database.BeginTransaction(deferred: false);
        foreach (var version in versions)
        {
            using var write = database.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = """
                INSERT INTO versions(id, meeting_id, payload) VALUES($id, $meeting, $payload);
                UPDATE meetings SET payload = json_set(payload, '$.CurrentVersionId', $id) WHERE id = $meeting;
                """;
            write.Parameters.AddWithValue("$id", version.Id.ToString());
            write.Parameters.AddWithValue("$meeting", version.MeetingId.ToString());
            write.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(version));
            if (write.ExecuteNonQuery() != 2) throw new InvalidOperationException("无法写入合成纪要版本。");
        }
        transaction.Commit();
    }
}
