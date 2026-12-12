namespace MeetingAudioAgent.Core.Domain;

public enum RecordingState { Discovered, WaitingStable, WaitingConfirmation, Ready, Queued, Preprocessing, Transcribing, Matching, Completed, Partial, Failed, Uncertain, SourceChanged }
public enum ChunkState { Pending, Requesting, ResponseSaved, Completed, Failed, ConfigurationError, Uncertain, SourceChanged }
public enum AttemptState { InFlight, ResponseSaved, Completed, Failed, Uncertain }
public enum IdentitySource { Unknown, Suggested, Manual, GroupInherited }
public enum CompletionPolicy { Stable, Strict }
public enum ExportFormat { Txt, Markdown, Srt, Json, ShareJson }
