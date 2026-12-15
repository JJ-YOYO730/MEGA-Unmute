using System.Globalization;
using System.IO;
using System.Security;
using System.Text.Json;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App.Diagnostics;

internal static class SupportCapture
{
    private const int ScanLimit = 4096;
    private const int EntryLimit = 48;
    private const int MetadataByteLimit = 128 * 1024;
    private const int EventLimit = 24;

    internal static object Read(AppPaths paths, SupportExportIds ids, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (preferences, configuredArchiveRoot) = ReadPreferences(paths.DataRoot);
        var root = Path.Combine(paths.DataRoot, "capture");
        return new
        {
            preferences,
            journal = ReadDirectory(Path.Combine(root, "capture-journal"), ".json",
                (document, id, modifiedUtc) => ReadJournal(document, id, modifiedUtc, ids, configuredArchiveRoot), ct),
            receipts = ReadDirectory(Path.Combine(root, "capture-metadata"), ".capture.json",
                (document, id, modifiedUtc) => ReadReceipt(document, id, modifiedUtc, ids), ct)
        };
    }

    private static (object View, string? ArchiveRoot) ReadPreferences(string dataRoot)
    {
        var path = Path.Combine(dataRoot, "capture-settings.json");
        var evidence = SupportFileProbe.Read(path, dataRoot);
        if (evidence.State != "Present") return (new { availability = evidence.State }, null);

        try
        {
            using var document = ReadJson(path);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (new { availability = "Malformed" }, null);

            var archiveRoot = String(root, "archiveRoot");
            var allowedProcesses = Property(root, "allowedProcesses");
            return (new
            {
                availability = "Available",
                savedLastModifiedUtc = evidence.LastModifiedUtc,
                archiveRootConfigured = !string.IsNullOrWhiteSpace(archiveRoot),
                autoRecordMeetings = Bool(root, "autoRecordMeetings"),
                microphoneDeviceConfigured = !string.IsNullOrWhiteSpace(String(root, "microphoneDeviceId")),
                rememberMicrophoneDevice = Bool(root, "rememberMicrophoneDevice"),
                followMeetingMicrophoneMute = Bool(root, "followMeetingMicrophoneMute"),
                allowedProcessCount = allowedProcesses.ValueKind == JsonValueKind.Array
                    ? (int?)allowedProcesses.GetArrayLength() : null,
                endDebounceSeconds = Count(root, "endDebounceSeconds")
            }, archiveRoot);
        }
        catch (JsonException) { return (new { availability = "Malformed" }, null); }
        catch (InvalidDataException) { return (new { availability = "Oversize" }, null); }
        catch (Exception error) when (FileError(error)) { return (new { availability = "Unavailable" }, null); }
    }

    private static object ReadDirectory(string directory, string suffix,
        Func<JsonElement, Guid, DateTimeOffset, object?> project, CancellationToken ct)
    {
        var availability = "Available";
        var scanTruncated = false;
        var scannedCount = 0;
        var malformedCount = 0;
        var unavailableCount = 0;
        var oversizeCount = 0;
        var skippedCount = 0;
        var candidates = new List<(string Path, Guid Id, DateTimeOffset ModifiedUtc)>();
        var entries = new List<object>();

        try
        {
            if (!IsLocalPlainDirectory(directory)) availability = "OutsideScope";
            else
            {
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*" + suffix, new EnumerationOptions
                {
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    IgnoreInaccessible = false
                }))
                {
                    ct.ThrowIfCancellationRequested();
                    if (scannedCount == ScanLimit)
                    {
                        scanTruncated = true;
                        break;
                    }

                    scannedCount++;
                    var name = file.Name;
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ||
                        !Guid.TryParseExact(name.AsSpan(0, name.Length - suffix.Length), "N", out var id) || id == Guid.Empty)
                    {
                        skippedCount++;
                        continue;
                    }

                    // The enumerator populates the last-write timestamp without opening each file.
                    candidates.Add((file.FullName, id, new DateTimeOffset(file.LastWriteTimeUtc)));
                }
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            availability = scannedCount == 0 ? "Missing" : "Incomplete";
        }
        catch (Exception error) when (FileError(error))
        {
            availability = scannedCount == 0 ? "Unavailable" : "Incomplete";
        }

        foreach (var candidate in candidates.OrderByDescending(item => item.ModifiedUtc).ThenBy(item => item.Id).Take(EntryLimit))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = ReadJson(candidate.Path);
                var value = project(document.RootElement, candidate.Id, candidate.ModifiedUtc);
                if (value is null) malformedCount++;
                else entries.Add(value);
            }
            catch (JsonException) { malformedCount++; }
            catch (InvalidDataException) { oversizeCount++; }
            catch (Exception error) when (FileError(error)) { unavailableCount++; }
        }

        return new
        {
            availability,
            scannedCount,
            scanTruncated,
            sampleTruncated = candidates.Count > EntryLimit,
            skippedCount,
            malformedCount,
            oversizeCount,
            unavailableCount,
            entries
        };
    }

    private static object? ReadJournal(JsonElement root, Guid expectedId, DateTimeOffset metadataLastModifiedUtc,
        SupportExportIds ids, string? configuredArchiveRoot)
    {
        if (!HasId(root, expectedId) || Time(root, "startedAt") is not { } startedUtc) return null;
        var state = Count(root, "state");
        var report = Property(root, "report");
        return new
        {
            captureId = ids.For("capture", expectedId),
            metadataLastModifiedUtc,
            startedUtc,
            endedUtc = Time(report, "endedAt"),
            durationMs = Milliseconds(report, "duration"),
            automatic = Bool(root, "automatic"),
            interrupted = Bool(root, "interrupted"),
            state = state switch
            {
                (long)CaptureFileState.Recording => nameof(CaptureFileState.Recording),
                (long)CaptureFileState.NeedsReview => nameof(CaptureFileState.NeedsReview),
                (long)CaptureFileState.ReadyToRegister => nameof(CaptureFileState.ReadyToRegister),
                _ => "Unknown"
            },
            reasonCode = Classify(String(root, "reason")),
            media = ReadMedia(report),
            filesAtExport = ReadArtifacts(String(root, "targetPath"), String(root, "destinationPath"), String(root, "archiveRoot"), configuredArchiveRoot)
        };
    }

    private static object? ReadReceipt(JsonElement root, Guid expectedId, DateTimeOffset metadataLastModifiedUtc, SupportExportIds ids)
    {
        if (!HasId(root, expectedId) || Time(root, "startedAt") is not { } startedUtc ||
            Count(root, "schemaVersion") is not { } schemaVersion) return null;

        // Receipt v2 is written before the final file move and does not prove that registration succeeded.
        if (schemaVersion != 2) return new { captureId = ids.For("capture", expectedId), metadataLastModifiedUtc,
            startedUtc, schemaVersion, state = "UnsupportedSchema" };

        var report = Property(root, "report");
        return new
        {
            captureId = ids.For("capture", expectedId),
            metadataLastModifiedUtc,
            schemaVersion,
            state = "ReceiptSaved",
            startedUtc,
            endedUtc = Time(root, "endedAt"),
            durationMs = Milliseconds(root, "duration"),
            automatic = Bool(report, "automatic"),
            interrupted = Bool(root, "interrupted"),
            savedFileBytes = Count(root, "fileLength"),
            media = ReadMedia(report)
        };
    }

    private static object ReadArtifacts(string? target, string? destination, string? savedArchiveRoot, string? configuredArchiveRoot)
    {
        if (string.IsNullOrWhiteSpace(target)) return new { availability = "TargetNotRecorded" };
        if (string.IsNullOrWhiteSpace(savedArchiveRoot) || string.IsNullOrWhiteSpace(configuredArchiveRoot))
            return new { availability = "ArchiveScopeUnknown" };

        try
        {
            if (!Path.IsPathFullyQualified(savedArchiveRoot) || !Path.IsPathFullyQualified(configuredArchiveRoot) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(savedArchiveRoot)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredArchiveRoot)), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(target), ".mp3", StringComparison.OrdinalIgnoreCase))
                return new { availability = "OutsideConfiguredArchive" };

            return new
            {
                availability = "Requested",
                final = SupportFileProbe.Read(destination ?? target, configuredArchiveRoot),
                partial = SupportFileProbe.Read(target + ".partial", configuredArchiveRoot),
                repaired = SupportFileProbe.Read(target + ".repaired", configuredArchiveRoot)
            };
        }
        catch (Exception error) when (FileError(error))
        {
            return new { availability = "Unavailable" };
        }
    }

    private static object? ReadMedia(JsonElement report)
    {
        if (report.ValueKind != JsonValueKind.Object) return null;
        var eventArray = Property(report, "events");
        var eventCount = eventArray.ValueKind == JsonValueKind.Array ? eventArray.GetArrayLength() : 0;
        var events = eventCount == 0 ? [] : eventArray.EnumerateArray().Skip(Math.Max(0, eventCount - EventLimit))
            .Select(item => new
            {
                atMs = Milliseconds(item, "at"),
                code = Classify(String(item, "description")) ?? "Other"
            }).ToArray();
        var meetingMuteCode = ClassifyMeetingMute(String(report, "meetingMuteStatus"));
        var channelCountsRetained = meetingMuteCode != "CaptureStateNotRetained";

        return new
        {
            microphoneReported = !string.IsNullOrWhiteSpace(String(report, "microphone")),
            computerOutputReported = !string.IsNullOrWhiteSpace(String(report, "computerOutput")),
            microphoneMuteCode = Classify(String(report, "microphoneMuteReason")),
            meetingMuteCode,
            sampleRateHz = CaptureTimeline.SampleRate,
            channelCountsRetained,
            microphoneFrames = channelCountsRetained ? Count(report, "microphoneFrames") : null,
            computerFrames = channelCountsRetained ? Count(report, "computerFrames") : null,
            microphoneZeroFilledFrames = channelCountsRetained ? Count(report, "microphoneSilentFrames") : null,
            computerZeroFilledFrames = channelCountsRetained ? Count(report, "computerSilentFrames") : null,
            framesWritten = Count(report, "framesWritten"),
            eventCount,
            eventsTruncated = eventCount > EventLimit,
            events
        };
    }

    private static string? ClassifyMeetingMute(string? value) => value switch
    {
        null or "" => null,
        "未保留状态" => "CaptureStateNotRetained",
        "会议静音跟随已关闭" => "Disabled",
        "已确认会议客户端静音" => "Muted",
        "已确认会议客户端麦克风开启" => "Unmuted",
        "正在确认会议静音状态" => "Pending",
        "会议静音状态已过期" + MeetingMuteObservation.RecordingFirstHint => "Expired",
        "未确认当前会议客户端" + MeetingMuteObservation.RecordingFirstHint => "ClientUnknown",
        "当前会议客户端未验证静音联动" + MeetingMuteObservation.RecordingFirstHint => "ClientUnsupported",
        "会议上下文无法唯一确认" + MeetingMuteObservation.RecordingFirstHint => "ContextAmbiguous",
        "读取会议静音状态超时" + MeetingMuteObservation.RecordingFirstHint => "ProbeTimedOut",
        "客户端安装路径未通过验证" + MeetingMuteObservation.RecordingFirstHint => "InstallationUnverified",
        "无法确认会议客户端静音状态" + MeetingMuteObservation.RecordingFirstHint => "Unknown",
        _ => "Other"
    };

    // These codes summarize known messages. All unrecognized text, device names and appended exceptions are discarded.
    private static string? Classify(string? value) => value switch
    {
        null or "" => null,
        "麦克风和播放设备均已中断，已暂存此前录音。" => "BothEndpointsLost",
        "麦克风和播放设备暂时中断，正在尝试重新连接，期间录音补零。" => "BothEndpointsReconnecting",
        "录音设备已重新连接，继续录音。" => "EndpointsReconnected",
        "麦克风设备不可用，左声道补零" => "MicrophoneUnavailable",
        "播放设备不可用，右声道补零" => "ComputerOutputUnavailable",
        "麦克风设备中断，左声道补零" => "MicrophoneLost",
        "播放设备中断，右声道补零" => "ComputerOutputLost",
        "无法切换到指定麦克风，保留当前输入" => "MicrophoneSwitchFailed",
        "手动关闭麦克风" => "MicrophoneManuallyMuted",
        "Windows 麦克风已静音" => "MicrophoneMutedByWindows",
        "会议客户端已静音" => "MicrophoneMutedByMeetingClient",
        "麦克风录音恢复" => "MicrophoneUnmuted",
        "根据暂存 MP3 的完整帧估算时长" => "RecoveredDurationFromMp3Frames",
        "自动录音不足 10 秒，恢复后可手动转写。" => "AutomaticCaptureTooShort",
        "持续无法确认会议音频活动，当前录音已停止并暂存。" => "MeetingAudioTrackingLost",
        "后续变更已省略" => "CaptureEventLimitReached",
        _ when value.StartsWith("改用系统默认麦克风 · ", StringComparison.Ordinal) => "DefaultMicrophoneFallback",
        _ when value.StartsWith("改用系统默认播放设备 · ", StringComparison.Ordinal) => "DefaultComputerOutputFallback",
        _ when value.StartsWith("麦克风 · ", StringComparison.Ordinal) => "MicrophoneOpened",
        _ when value.StartsWith("电脑声音设备 · ", StringComparison.Ordinal) => "ComputerOutputOpened",
        _ when value.StartsWith("录音写入中断：", StringComparison.Ordinal) => "WriteFailed",
        _ when value.StartsWith("录音收尾失败：", StringComparison.Ordinal) => "FinalizationFailed",
        _ when value.StartsWith("无法关闭录音文件：", StringComparison.Ordinal) => "CloseFailed",
        _ => "Other"
    };

    private static JsonDocument ReadJson(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("Not a plain metadata file");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = stream.Length;
        if (length > MetadataByteLimit) throw new InvalidDataException("Metadata exceeds diagnostic read limit");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        var offset = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        return JsonDocument.Parse(bytes.AsMemory(offset), new JsonDocumentOptions { MaxDepth = 24 });
    }

    private static bool IsLocalPlainDirectory(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) return false;
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || root[1] != ':' || path.AsSpan(root.Length).Contains(':') ||
            new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Ram)) return false;

        var component = root;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            component = Path.Combine(component, part);
            var attributes = File.GetAttributes(component);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0) return false;
        }
        return true;
    }

    private static bool FileError(Exception error) => error is IOException or UnauthorizedAccessException or
        SecurityException or ArgumentException or NotSupportedException;

    private static JsonElement Property(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return default;
        if (root.TryGetProperty(name, out var value)) return value;
        // Capture preferences use PascalCase. The journal and receipt use camelCase.
        return root.TryGetProperty(char.ToUpperInvariant(name[0]) + name[1..], out value) ? value : default;
    }

    private static string? String(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static bool? Bool(JsonElement root, string name) => Property(root, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static long? Count(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) && count >= 0
            ? count : null;

    private static DateTimeOffset? Time(JsonElement root, string name) =>
        Property(root, name) is { ValueKind: JsonValueKind.String } value && value.TryGetDateTimeOffset(out var time)
            ? time.ToUniversalTime() : null;

    private static double? Milliseconds(JsonElement root, string name) =>
        String(root, name) is { Length: <= 40 } value && TimeSpan.TryParseExact(value, "c", CultureInfo.InvariantCulture, out var duration) &&
        duration >= TimeSpan.Zero ? Math.Round(duration.TotalMilliseconds, 3) : null;

    private static bool HasId(JsonElement root, Guid expectedId) =>
        Property(root, "id") is { ValueKind: JsonValueKind.String } value && value.TryGetGuid(out var id) && id == expectedId;
}
