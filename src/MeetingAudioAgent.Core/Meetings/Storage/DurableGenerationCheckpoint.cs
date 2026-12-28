using MeetingAudioAgent.Core.TextProcessing;

namespace MeetingAudioAgent.Core.Meetings.Storage;

internal sealed class DurableGenerationCheckpoint(MeetingMinutesRepository repository, Guid jobId, TextUsageContext? usageContext = null,
    Func<CancellationToken, Task>? beforeRequest = null) : IGenerationCheckpoint
{
    public TextUsageContext? UsageContext => usageContext;
    public async Task<string> GetOrRequestAsync(string stepKey, string requestFingerprint,
        Func<CancellationToken, Task<string>> request, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestFingerprint);
        ct.ThrowIfCancellationRequested();
        // BeginStep atomically claims this key without holding a lock through the request.
        var step = repository.BeginStep(jobId, stepKey, requestFingerprint, out var started);
        if (!started)
        {
            // An invalid, exhausted retry is parsed again to show its exact field error.
            if (step.Fingerprint == requestFingerprint && step.State is (CheckpointState.ResponseSaved or CheckpointState.Invalid)
                && step.Response is { } cached) return cached;
            if (step.State is CheckpointState.Requesting or CheckpointState.Uncertain)
                throw new GenerationFailureException("该步骤结果不确定，请确认后手动重试", true, stepKey);
            throw new GenerationFailureException(step.Error ?? "该步骤失败，请手动重试", stepKey: stepKey);
        }
        try
        {
            if (beforeRequest is not null) await beforeRequest(ct);
            var response = await request(ct);
            repository.SaveStep(step with { State = CheckpointState.ResponseSaved, Response = response, Error = null });
            return response;
        }
        catch (TextRequestNotSentException)
        {
            repository.SaveStep(step with { State = CheckpointState.Invalid });
            throw;
        }
        catch (ObsoleteMeetingSourceException)
        {
            repository.SaveStep(step with { State = CheckpointState.Invalid });
            throw;
        }
        catch (Exception ex)
        {
            var uncertain = ex is not GenerationFailureException failure || failure.Uncertain;
            repository.SaveStep(step with { State = uncertain ? CheckpointState.Uncertain : CheckpointState.Failed,
                Error = ex.Message });
            throw new GenerationFailureException(ex.Message, uncertain, stepKey,
                ex is GenerationFailureException { InvalidResponse: true }, ex);
        }
    }

    public Task InvalidateAsync(string stepKey, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (repository.GetStep(jobId, stepKey) is { State: CheckpointState.ResponseSaved or CheckpointState.Failed } step)
            repository.SaveStep(step with { State = CheckpointState.Invalid,
                Error = step.Error ?? "完整响应未通过校验；仅此步骤需重新请求" });
        return Task.CompletedTask;
    }
}
