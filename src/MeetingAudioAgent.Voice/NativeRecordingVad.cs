using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MeetingAudioAgent.Voice;

internal sealed class NativeRecordingVad : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "sherpa-onnx-c-api";

    internal NativeRecordingVad(string model, int sampleRate, int window) : base(ownsHandle: true)
    {
        // The managed sherpa-onnx 2.0.1 wrapper marshals model paths as ANSI; the native API uses UTF-8.
        var config = new VadConfig
        {
            Silero = new() { Model = model, Threshold = 0.5f, MinSilence = 0.25f, MinSpeech = 0.20f,
                Window = window, MaxSpeech = 20 },
            SampleRate = sampleRate, Threads = 1, Provider = "cpu"
        };
        SetHandle(SherpaOnnxCreateVoiceActivityDetector(ref config, 30));
        if (IsInvalid) throw new InvalidOperationException("本地人声检测模型加载失败");
    }

    internal void Accept(float[] samples) => SherpaOnnxVoiceActivityDetectorAcceptWaveform(this, samples, samples.Length);
    internal void Flush() => SherpaOnnxVoiceActivityDetectorFlush(this);

    internal bool TryTakeSegment(out (long Start, int Samples) segment)
    {
        segment = default;
        if (SherpaOnnxVoiceActivityDetectorEmpty(this) != 0) return false;
        var pointer = SherpaOnnxVoiceActivityDetectorFront(this);
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("本地人声检测未返回区间");
        try
        {
            var value = Marshal.PtrToStructure<SpeechSegment>(pointer);
            segment = (value.Start, value.Length);
        }
        finally { SherpaOnnxDestroySpeechSegment(pointer); }
        SherpaOnnxVoiceActivityDetectorPop(this);
        return true;
    }

    protected override bool ReleaseHandle()
    {
        SherpaOnnxDestroyVoiceActivityDetector(handle);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModelConfig
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string? Model;
        public float Threshold, MinSilence, MinSpeech;
        public int Window;
        public float MaxSpeech;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VadConfig
    {
        public ModelConfig Silero;
        public int SampleRate, Threads;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string Provider;
        public int Debug;
        public ModelConfig TenVad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpeechSegment
    {
        public long Start;
        public IntPtr Samples;
        public int Length;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateVoiceActivityDetector(ref VadConfig config, float bufferSeconds);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyVoiceActivityDetector(IntPtr detector);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxVoiceActivityDetectorAcceptWaveform(NativeRecordingVad detector, float[] samples, int length);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SherpaOnnxVoiceActivityDetectorEmpty(NativeRecordingVad detector);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxVoiceActivityDetectorFront(NativeRecordingVad detector);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroySpeechSegment(IntPtr segment);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxVoiceActivityDetectorPop(NativeRecordingVad detector);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxVoiceActivityDetectorFlush(NativeRecordingVad detector);
}
