using System.Runtime.InteropServices;

namespace MeetingAudioAgent.Core.Domain;

// Used only alongside visible speaker observations. This is not a silence detector,
// a voiceprint, or evidence that the computer mix came from a specific application.
internal static class MeetingStereo
{
    internal const int BinMs = 100;
    private const int SamplesPerBin = 1600;
    private const byte Quiet = 0, Local = 1, Remote = 2, Mixed = 3;

    internal static bool HasRelevantPage(Recording recording) =>
        recording.ChannelLayout == CaptureChannelLayout.LeftMicrophoneRightComputer &&
        recording.SegmentRecordingIds is not { Count: > 0 } &&
        recording.Capture is { MeetingPageSpeakerLabelsRevoked: false, DingTalkSpeakerSamples: { } frames } &&
        frames.Any(f => f.Available && f.Name is not null && f.Provider is MeetingPageProvider.WeCom or MeetingPageProvider.Feishu);

    internal static byte[] Measure(ReadOnlySpan<byte> mic, ReadOnlySpan<byte> computer)
    {
        var left = MemoryMarshal.Cast<byte, short>(mic);
        var right = MemoryMarshal.Cast<byte, short>(computer);
        var bins = new byte[Math.Min(left.Length, right.Length) / SamplesPerBin];
        for (int i = 0; i < bins.Length; i++)
        {
            long l = 0, r = 0;
            int from = i * SamplesPerBin;
            for (int j = from; j < from + SamplesPerBin; j++)
            {
                l += left[j] * left[j];
                r += right[j] * right[j];
            }
            // Compare energy (3x RMS = 9x energy). Ignore quiet background on both sides.
            const long floor = 120L * 120 * SamplesPerBin;
            bins[i] = r >= floor && r >= 9 * l ? Remote :
                l >= floor && l >= 9 * r ? Local : Math.Max(l, r) >= floor ? Mixed : Quiet;
        }
        return bins;
    }

    // Don't allow silence, a notification, or a short burst inside local speech to carry a name.
    internal static bool RemoteDominates(byte[] bins, long fromMs, long toMs) =>
        Dominates(bins, fromMs, toMs, Remote);

    internal static bool LocalDominates(byte[] bins, long fromMs, long toMs) =>
        Dominates(bins, fromMs, toMs, Local);

    private static bool Dominates(byte[] bins, long fromMs, long toMs, byte target)
    {
        if (fromMs < 0 || toMs <= fromMs || toMs / BinMs > bins.Length) return false;
        int start = (int)((fromMs + BinMs - 1) / BinMs), end = (int)(toMs / BinMs);
        int dominant = 0, opposed = 0, run = 0;
        for (int i = start; i < end; i++)
        {
            if (bins[i] == target) dominant++;
            else if (bins[i] != Quiet) opposed++;
            run = bins[i] == (target == Local ? Remote : Local) ? run + 1 : 0;
            if (run >= 3) return false;
        }
        return dominant >= 5 && dominant * 5 >= (end - start) * 2 && dominant >= 4 * opposed;
    }
}
