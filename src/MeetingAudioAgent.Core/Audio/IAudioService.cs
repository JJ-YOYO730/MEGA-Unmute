using MeetingAudioAgent.Core.Domain;
namespace MeetingAudioAgent.Core.Audio;

public interface IAudioService { Task<IReadOnlyList<Chunk>> PrepareAsync(Recording recording, CancellationToken ct = default); }
