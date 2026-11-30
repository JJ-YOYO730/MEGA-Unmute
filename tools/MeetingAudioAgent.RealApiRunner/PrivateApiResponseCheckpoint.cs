using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.RealApiRunner;

internal sealed record AsrChunkContext(Guid RecordingId, Guid ChunkId, int Index, string ChunkSha256,
    string ConfigVersion, long StartSample, long SampleCount, int SampleRate);

/// <summary>
/// Retains an already received response before production redaction/parsing can fail.
/// Plain response bytes exist only in memory; persisted bytes use current-user DPAPI.
/// This private diagnostic checkpoint has no automatic replay or retry path.
/// </summary>
internal sealed class PrivateApiResponseCheckpoint(AppPaths paths)
{
    public (string FileName, int ProtectedBytes) Save(Guid call, string transport, string? endpoint,
        string model, string? reasoningEffort, string? stage, AsrChunkContext? chunk, int status,
        string? requestId, byte[] responseBytes)
    {
        if (transport is not ("asr" or "text")) throw new InvalidOperationException("Private response checkpoint requires a known transport.");
        if (transport == "asr" && chunk is null) throw new InvalidOperationException("ASR private checkpoint requires its exact chunk context.");
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(stage))
            throw new InvalidOperationException("Private response checkpoint requires its exact endpoint and processing stage.");
        var filename = call.ToString("N") + ".dpapi";
        var directory = Path.Combine(paths.DataRoot, "private-response-checkpoints");
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2, capturedAtUtc = DateTimeOffset.UtcNow, call, transport, endpoint,
            model = SafeText.Identifier(model), reasoningEffort = SafeText.Identifier(reasoningEffort),
            stage = SafeText.Error(stage), chunk,
            httpStatus = status, requestId = SafeText.Identifier(requestId), responseBytes
        });
        byte[] protectedPayload;
        try { protectedPayload = ProtectedData.Protect(payload, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(payload); }
        Directory.CreateDirectory(directory);
        AtomicFile.WriteAllBytes(Path.Combine(directory, filename), protectedPayload);
        return (filename, protectedPayload.Length);
    }
}
