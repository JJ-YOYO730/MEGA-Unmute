using MeetingAudioAgent.Core.Contracts;

namespace MeetingAudioAgent.App;

// Exercises a delayed local export without blocking the WPF Dispatcher or making a network request.
internal sealed class SmokeVoiceService(IVoiceService inner) : IVoiceService, IDisposable
{
    private PendingRead? _nextRead;
    private PendingRead? _nextMatch;
    internal sealed class PendingRead
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    public PendingRead DelayNextPersonsRead()
    {
        var read = new PendingRead();
        if (Interlocked.CompareExchange(ref _nextRead, read, null) is not null) throw new InvalidOperationException("已有待验证的延迟读取。");
        return read;
    }
    public async Task<IReadOnlyList<PersonProfile>> GetPersonsAsync(CancellationToken ct = default)
    {
        var read = Interlocked.Exchange(ref _nextRead, null);
        if (read is not null) { read.Entered.TrySetResult(); await read.Release.Task.WaitAsync(ct); }
        return await inner.GetPersonsAsync(ct);
    }
    public PendingRead DelayNextMatch()
    {
        var read = new PendingRead();
        if (Interlocked.CompareExchange(ref _nextMatch, read, null) is not null) throw new InvalidOperationException("已有待验证的延迟匹配。");
        return read;
    }
    public bool IsCompatibleReference(VoiceSampleInfo sample) => inner.IsCompatibleReference(sample);
    public Task<VoiceStatus> GetStatusAsync(CancellationToken ct = default) => inner.GetStatusAsync(ct);
    public async Task<VoiceMatchResult> MatchAsync(VoiceMatchRequest request, CancellationToken ct = default)
    {
        var read = Interlocked.Exchange(ref _nextMatch, null);
        if (read is not null) { read.Entered.TrySetResult(); await read.Release.Task.WaitAsync(ct); }
        return await inner.MatchAsync(request, ct);
    }
    public Task<PersonProfile> CreatePersonAsync(string name, CancellationToken ct = default) => inner.CreatePersonAsync(name, ct);
    public Task RenamePersonAsync(Guid personId, string name, CancellationToken ct = default) => inner.RenamePersonAsync(personId, name, ct);
    public Task<IReadOnlyList<VoiceSampleInfo>> GetSamplesAsync(Guid personId, CancellationToken ct = default) => inner.GetSamplesAsync(personId, ct);
    public Task<VoiceSampleInfo> RegisterSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => inner.RegisterSampleAsync(request, ct);
    public Task<VoiceRegistration> RegisterConfirmedSampleAsync(VoiceEnrollmentRequest request, CancellationToken ct = default) => inner.RegisterConfirmedSampleAsync(request, ct);
    public Task ReviewSampleAsync(VoiceSampleInfo expected, Guid personId, bool paused, string reason, CancellationToken ct = default) => inner.ReviewSampleAsync(expected, personId, paused, reason, ct);
    public Task RemoveSampleAsync(Guid sampleId, CancellationToken ct = default) => inner.RemoveSampleAsync(sampleId, ct);
    public Task MergePersonsAsync(Guid sourcePersonId, Guid targetPersonId, CancellationToken ct = default) => inner.MergePersonsAsync(sourcePersonId, targetPersonId, ct);
    public Task DeletePersonAsync(Guid personId, CancellationToken ct = default) => inner.DeletePersonAsync(personId, ct);
    public Task BackupAsync(string destinationPath, CancellationToken ct = default) => inner.BackupAsync(destinationPath, ct);
    public void Dispose() { if (inner is IDisposable disposable) disposable.Dispose(); }
}
