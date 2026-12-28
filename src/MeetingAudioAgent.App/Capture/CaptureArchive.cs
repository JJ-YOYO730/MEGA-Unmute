using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeetingAudioAgent.Core.Domain;
using MeetingAudioAgent.Core.Export;
using MeetingAudioAgent.Core.Intake;
using NAudio.Wave;

namespace MeetingAudioAgent.App.Capture;

internal enum CaptureFileState { Recording, NeedsReview, ReadyToRegister }

internal sealed record CaptureJournalEntry(
    Guid Id, string ArchiveRoot, string Title, string? MeetingProcess, DateTimeOffset StartedAt,
    bool Automatic, CaptureFileState State = CaptureFileState.Recording, CaptureReport? Report = null,
    string? Reason = null, bool Interrupted = false, string? TargetPath = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<DingTalkSpeakerSample>? DingTalkSpeakerSamples { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    internal PageSamplingIssue SpeakerPageIssue { get; init; }

    // TargetPath remains the writer's base path for live observers and pre-upgrade journals.
    // DestinationPath reserves a meeting name, but no meeting directory exists until the check passes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DestinationPath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptureScreening? Screening { get; init; }

    // Separate from Report: older readers interpret Report.Duration as the final
    // recording length during recovery. They safely ignore this optional checkpoint.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptureReport? ProgressReport { get; init; }

    internal string FinalPath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DestinationPath)) return DestinationPath;
            if (!string.IsNullOrWhiteSpace(TargetPath)) return TargetPath;
            var local = StartedAt.ToLocalTime();
            // Journals without an explicit TargetPath predate the day folders.
            var day = DateOnly.FromDateTime(local.DateTime);
            var folder = FormattableString.Invariant($"{local:yyyy-MM-dd HH-mm} {UnifiedArchiveLayout.CleanTitle(Title)}");
            return Path.Combine(ArchiveRoot, UnifiedArchiveLayout.WeekBucket(day), folder,
                UnifiedArchiveLayout.FilePrefix(day, Title) + "_原始录音.mp3");
        }
    }
    internal static string StagingPath(string root, Guid id) => Path.Combine(root, $"~_capture_{id:N}.mp3");
    private string StagingBase => DestinationPath is null ? FinalPath : StagingPath(ArchiveRoot, Id);
    internal string PartialPath => StagingBase + ".partial";
    internal string RepairedPath => StagingBase + ".repaired";
}

internal sealed class CaptureArchive(string stateDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _dataRoot = Path.GetDirectoryName(Path.GetFullPath(stateDirectory)) ?? stateDirectory;
    private readonly string _journalDirectory = Path.Combine(stateDirectory, "capture-journal");
    private readonly string _metadataDirectory = Path.Combine(stateDirectory, "capture-metadata");

    internal string ReceiptPath(CaptureJournalEntry entry) =>
        Path.Combine(_metadataDirectory, entry.Id.ToString("N") + ".capture.json");

    internal CaptureJournalEntry Prepare(string root, string title, string? meetingProcess, DateTimeOffset startedAt, bool automatic)
    {
        if (!Path.IsPathFullyQualified(root)) throw new IOException("请选择一个有效的录音归档文件夹。");
        var fullRoot = PathPolicy.Normalize(root);
        var local = startedAt.ToLocalTime();
        var week = UnifiedArchiveLayout.DayBucket(local);
        var baseFolder = UnifiedArchiveLayout.FolderStem(local, title);
        var fileName = UnifiedArchiveLayout.RawAudioFileName(local, title, ".mp3");
        var bucket = Path.Combine(fullRoot, week);
        if (!StringComparer.OrdinalIgnoreCase.Equals(PathPolicy.Normalize(bucket), bucket) || File.Exists(bucket) || File.Exists(Path.GetDirectoryName(bucket)))
            throw new IOException("录音日期目录不可用，请检查归档目录。");
        var id = Guid.NewGuid();
        lock (MeetingArchiveFolders.Gate)
        {
            string stem;
            try
            {
                var layout = new MeetingArchiveFolders(_dataRoot, fullRoot, id, captureJournal: _journalDirectory);
                stem = layout.Candidates(week, baseFolder).First();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A busy text index must not make us lose the start of the meeting.
                stem = $"{baseFolder}-{id.ToString("N")[..10]}";
            }
            var folder = Path.Combine(bucket, stem);
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any() ||
                !StringComparer.OrdinalIgnoreCase.Equals(PathPolicy.Normalize(folder), folder))
                throw new IOException("录音归档位置已改变，请检查保存目录。");
            var entry = new CaptureJournalEntry(id, fullRoot, title, meetingProcess, startedAt, automatic,
                TargetPath: CaptureJournalEntry.StagingPath(fullRoot, id))
            {
                DestinationPath = Path.Combine(folder, fileName)
            };
            Directory.CreateDirectory(fullRoot);
            Directory.CreateDirectory(_metadataDirectory);
            Save(entry);
            return entry;
        }
    }

    internal void Checkpoint(CaptureJournalEntry entry, CaptureReport report)
    {
        if (entry.State != CaptureFileState.Recording || report.Id != entry.Id || report.EndedAt is not null)
            throw new InvalidOperationException("仅能暂存正在录制的本场录音报告。");
        Save(entry with { ProgressReport = report });
    }

    internal CaptureJournalEntry NeedsReview(CaptureJournalEntry entry, string reason, CaptureReport? report)
    {
        entry = entry with { State = CaptureFileState.NeedsReview, Reason = reason, Report = report };
        Save(entry);
        return entry;
    }

    internal bool DiscardUnopened(CaptureJournalEntry entry)
    {
        if (File.Exists(entry.PartialPath) || File.Exists(entry.FinalPath) || File.Exists(entry.RepairedPath))
            return false;
        try
        {
            File.Delete(JournalPath(entry.Id));
            if (entry.DestinationPath is null && Path.GetDirectoryName(entry.FinalPath) is { } folder &&
                Path.GetDirectoryName(folder) is { } parent)
            {
                var bucket = Path.GetRelativePath(entry.ArchiveRoot, parent);
                if (UnifiedArchiveLayout.IsDayBucket(bucket))
                {
                    UnifiedArchiveLayout.DeleteIfEmpty(folder);
                    UnifiedArchiveLayout.DeleteEmptyBucket(entry.ArchiveRoot, bucket);
                }
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    internal CaptureJournalEntry Seal(CaptureJournalEntry entry, CaptureReport report, bool interrupted)
    {
        entry = entry with { State = CaptureFileState.ReadyToRegister, Report = report, ProgressReport = null, Interrupted = interrupted, Reason = null };
        Save(entry);
        return entry;
    }

    internal async Task<CapturedRecording> PublishAsync(CaptureJournalEntry entry, CancellationToken ct = default,
        Func<string, TimeSpan, CancellationToken, Task<(string? Reason, string? Error)>>? screen = null)
    {
        if (entry.State != CaptureFileState.ReadyToRegister || entry.Report?.EndedAt is not { } endedAt)
            throw new InvalidOperationException("录音尚未完成封存。");

        var stagedFile = entry.Interrupted ? entry.RepairedPath : entry.PartialPath;
        var chooseDestination = entry.DestinationPath is not null && entry.Screening is null && screen is not null;
        var published = !chooseDestination && File.Exists(entry.FinalPath);
        var availablePath = published ? entry.FinalPath : stagedFile;
        var receiptPath = ReceiptPath(entry);
        // A previously published file can only be resumed after our atomic move. Do not
        // mistake an unrelated file that appeared at the destination for our own recording.
        if (published && (File.Exists(stagedFile) || !File.Exists(receiptPath)))
            throw new IOException("录音目标已被其他文件占用，已保留原文件和暂存录音。请移走同名文件后重试。");
        if (!StringComparer.OrdinalIgnoreCase.Equals(PathPolicy.Normalize(availablePath), Path.GetFullPath(availablePath)))
            throw new IOException("录音保存路径发生变化，请核对归档目录。");
        if (!published && !File.Exists(receiptPath) && PortableCaptureTag.HasMarker(stagedFile, staged: true))
            await PortableCaptureTag.SealAsync(stagedFile, entry.Id, entry.StartedAt, endedAt,
                entry.Report.Duration, entry.Interrupted, ct).ConfigureAwait(false);
        long fileLength;
        string sha256;
        using (var source = new FileStream(availablePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                   64 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous))
        {
            fileLength = source.Length;
            if (fileLength <= 0) throw new InvalidDataException("本地录音文件没有音频数据。");
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, ct).ConfigureAwait(false));
            if (chooseDestination)
            {
                // Check exactly the bytes that will be registered. Never run VAD twice or change
                // the filtering decision when a failed registration is resumed after a restart.
                var (reason, error) = await screen!(availablePath, entry.Report.Duration, ct).ConfigureAwait(false);
                entry = entry with
                {
                    Screening = new(sha256, reason, error),
                    DestinationPath = reason is null ? entry.DestinationPath : FilteredPath(entry)
                };
            }
            if (entry.Screening is { } check && !StringComparer.OrdinalIgnoreCase.Equals(check.Sha256, sha256))
                throw new InvalidDataException("录音在过滤检查后发生变化，已保留录音供核对。");
        }

        ct.ThrowIfCancellationRequested();
        if (entry.DestinationPath is not null)
        {
            var target = entry.FinalPath;
            if (!Path.IsPathFullyQualified(target) || !StringComparer.OrdinalIgnoreCase.Equals(PathPolicy.Normalize(target), target)
                || !PathPolicy.IsWithinNormalized(target, entry.ArchiveRoot))
                throw new IOException("录音保存路径发生变化，请核对归档目录。");
            if (chooseDestination) Save(entry);
            if (!published && (File.Exists(target) || Directory.Exists(target)))
                throw new IOException("录音目标已被其他文件占用，已保留暂存录音。请移走同名文件后重试。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        }
        // Store the receipt in internal metadata directory so user folders stay clean.
        Directory.CreateDirectory(_metadataDirectory);
        if (File.Exists(receiptPath))
        {
            using var savedReceipt = File.OpenRead(receiptPath);
            var original = JsonSerializer.Deserialize<CaptureReceipt>(savedReceipt, JsonOptions);
            if (original is null || original.SchemaVersion != 2 || original.Id != entry.Id ||
                original.FileLength != fileLength || !string.Equals(original.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("录音与保存时的校验值不一致。");
        }
        else WriteAtomic(receiptPath, new CaptureReceipt(2, entry.Id, entry.StartedAt, endedAt,
            entry.Report.Duration, entry.Interrupted, fileLength, sha256, entry.Report));
        if (!published) File.Move(stagedFile, entry.FinalPath);

        return new(entry.Id, entry.FinalPath, entry.ArchiveRoot, entry.Title, entry.MeetingProcess,
            entry.StartedAt, endedAt, entry.Report.Duration, entry.Interrupted)
        {
            DingTalkSpeakerSamples = entry.DingTalkSpeakerSamples,
            SpeakerPageIssue = entry.SpeakerPageIssue,
            Screening = entry.Screening
        };
    }

    private static string FilteredPath(CaptureJournalEntry entry)
    {
        var local = entry.StartedAt.ToLocalTime();
        var title = UnifiedArchiveLayout.CleanTitle(entry.Title);
        var name = FormattableString.Invariant($"{local:yyyy-MM-dd_HH-mm-ss}_{title}_{entry.Id.ToString("N")[..10]}.mp3");
        return Path.Combine(entry.ArchiveRoot, UnifiedArchiveLayout.FilteredDirectoryName, name);
    }

    internal void Acknowledge(CaptureJournalEntry entry)
    {
        if (entry.Interrupted) File.Delete(entry.PartialPath);
        File.Delete(JournalPath(entry.Id));
    }

    internal CaptureJournalEntry Recover(CaptureJournalEntry entry)
    {
        if (entry.State == CaptureFileState.ReadyToRegister) return entry;
        if (!File.Exists(entry.PartialPath)) throw new FileNotFoundException("没有可恢复的录音数据。", entry.PartialPath);

        var (frames, length) = ReadCompleteMp3Prefix(entry.PartialPath);
        if (frames == 0) throw new InvalidDataException("暂存文件中没有完整的立体声 MP3 音频帧。");

        // Preserve the interrupted original until the repaired copy has been registered.
        var workPath = entry.RepairedPath + ".tmp";
        using (var input = File.OpenRead(entry.PartialPath))
        using (var output = new FileStream(workPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[64 * 1024];
            while (length > 0)
            {
                var count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
                if (count == 0) throw new EndOfStreamException("暂存文件已发生变化。");
                output.Write(buffer, 0, count);
                length -= count;
            }
            output.Flush(flushToDisk: true);
        }
        File.Move(workPath, entry.RepairedPath, overwrite: true);

        var recoveredDuration = TimeSpan.FromSeconds((double)frames / CaptureTimeline.SampleRate);
        // A crash checkpoint describes the last observed channel changes. Its duration
        // is not a stop time and must not truncate audio flushed after that checkpoint.
        var duration = entry.Report is { EndedAt: not null, Duration: var known } && known > TimeSpan.Zero &&
            known <= recoveredDuration ? known : recoveredDuration;
        var report = (entry.Report ?? entry.ProgressReport) is { } existing ? existing with
        {
            EndedAt = entry.StartedAt + duration, Duration = duration,
            Events = existing.EndedAt.HasValue ? existing.Events : (existing.Events ?? []).Where(item => item.At <= duration)
                .Append(new CaptureEvent(duration, $"已按完整音频帧恢复，设备和补零统计仅截至中断前最后一次记录（{existing.Duration.TotalSeconds:0.0} 秒）。")).ToArray()
        } :
            new CaptureReport(entry.Id, entry.Title, entry.StartedAt,
                entry.StartedAt + duration, duration, entry.Automatic, null, null, null, "未保留状态",
                0, 0, 0, 0, frames, [new(TimeSpan.Zero, "根据暂存 MP3 的完整帧估算时长")]);
        return Seal(entry, report, interrupted: true);
    }

    internal IReadOnlyList<CaptureJournalEntry> Load()
    {
        if (!Directory.Exists(_journalDirectory)) return [];
        var entries = new List<CaptureJournalEntry>();
        foreach (var path in Directory.EnumerateFiles(_journalDirectory, "*.json"))
        {
            try
            {
                using var stream = File.OpenRead(path);
                var entry = JsonSerializer.Deserialize<CaptureJournalEntry>(stream, JsonOptions);
                if (entry is not null && entry.Id != Guid.Empty && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) &&
                    entry.Id == id && !string.IsNullOrWhiteSpace(entry.ArchiveRoot) && Path.IsPathFullyQualified(entry.ArchiveRoot)
                    && (entry.DestinationPath is null || StringComparer.OrdinalIgnoreCase.Equals(entry.TargetPath,
                        CaptureJournalEntry.StagingPath(entry.ArchiveRoot, id)))) entries.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Debug.WriteLine("录音恢复记录不可读：" + ex.Message);
            }
        }
        return entries.OrderByDescending(entry => entry.StartedAt).ToArray();
    }

    internal static CapturePending Pending(CaptureJournalEntry entry)
    {
        var ready = entry.State == CaptureFileState.ReadyToRegister;
        var final = ready && File.Exists(entry.FinalPath);
        var staged = ready && entry.Interrupted ? entry.RepairedPath : entry.PartialPath;
        var path = final && !File.Exists(staged) ? entry.FinalPath : staged;
        bool hasAudio;
        try { hasAudio = new FileInfo(path).Length > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { hasAudio = false; }
        return new(entry.Id, entry.Title, entry.StartedAt, path,
            entry.Reason ?? (ready ? "录音已保存，等待加入录音列表。" :
                hasAudio ? "上次录音未正常结束，可恢复已写入的完整音频。" : null), ready, final || hasAudio);
    }

    private void Save(CaptureJournalEntry entry)
    {
        Directory.CreateDirectory(_journalDirectory);
        WriteAtomic(JournalPath(entry.Id), entry);
    }

    private string JournalPath(Guid id) => Path.Combine(_journalDirectory, id.ToString("N") + ".json");

    private static void WriteAtomic<T>(string path, T data)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, data, JsonOptions);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
        }
    }

    private static (long Frames, long Length) ReadCompleteMp3Prefix(string path)
    {
        using var file = File.OpenRead(path);
        long frameCount = 0;
        long completeLength = 0;
        while (file.Position + 4 <= file.Length)
        {
            var previous = file.Position;
            Mp3Frame? frame;
            try { frame = Mp3Frame.LoadFromStream(file, readData: false); }
            catch (EndOfStreamException) { break; }
            if (frame is null || frame.SampleRate != CaptureTimeline.SampleRate || frame.ChannelMode == ChannelMode.Mono ||
                file.Position > file.Length || file.Position - previous != frame.FrameLength && frameCount > 0) break;
            frameCount += frame.SampleCount;
            completeLength = file.Position;
        }
        return (frameCount, completeLength);
    }

    private sealed record CaptureReceipt(int SchemaVersion, Guid Id, DateTimeOffset StartedAt,
        DateTimeOffset EndedAt, TimeSpan Duration, bool Interrupted, long FileLength, string Sha256, CaptureReport Report);
}
