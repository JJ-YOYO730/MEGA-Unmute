using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SherpaOnnx;

namespace MeetingAudioAgent.Voice;

/// <summary>CPU-only real CAM++ inference. Callers serialize access to this native extractor.</summary>
public sealed class CampPlusExtractor : IDisposable
{
    private readonly ExtractorHandle handle;
    public int Dimensions { get; }
    public CampPlusExtractor(string modelPath)
    {
        // 2.0.1's managed config uses LPStr (Windows ANSI). Its native API expects UTF-8.
        // Keep the official ABI and stream API, but marshal these two strings explicitly.
        // Validate the returned pointer before any dimension/stream call: the SDK wrapper
        // otherwise dereferences a null native handle when model creation fails.
        var config = new Utf8ExtractorConfig { Model = Path.GetFullPath(modelPath), NumThreads = 2, Provider = "cpu", Debug = 0 };
        var pointer = Native.SherpaOnnxCreateSpeakerEmbeddingExtractor(ref config);
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("本地声音模型加载失败，未创建本机提取器。");
        handle = new(pointer);
        Dimensions = Native.SherpaOnnxSpeakerEmbeddingExtractorDim(handle);
        if (Dimensions <= 0) { handle.Dispose(); throw new InvalidOperationException("本地声音模型加载后未返回有效维数。"); }
    }
    public float[] Extract(float[] samples)
    {
        ObjectDisposedException.ThrowIf(handle.IsClosed,this);
        var pointer = Native.SherpaOnnxSpeakerEmbeddingExtractorCreateStream(handle);
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("无法创建本地声音分析流。");
        using var stream = new OnlineStream(pointer);
        stream.AcceptWaveform(16000,samples);
        stream.InputFinished();
        if (Native.SherpaOnnxSpeakerEmbeddingExtractorIsReady(handle,stream.Handle) == 0)
            throw new VoiceQualityException("有效声音不足，模型无法提取人物向量。");
        var embedding = Native.SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding(handle,stream.Handle);
        if (embedding == IntPtr.Zero) throw new InvalidOperationException("模型未返回有效人物向量。");
        try
        {
            var result = new float[Dimensions]; Marshal.Copy(embedding,result,0,Dimensions);
            return VoiceMatcher.Normalize(result);
        }
        finally { Native.SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding(embedding); }
    }
    public void Dispose() => handle.Dispose();
    [StructLayout(LayoutKind.Sequential)]
    private struct Utf8ExtractorConfig
    {
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string Model;
        public int NumThreads;
        public int Debug;
        [MarshalAs(UnmanagedType.LPUTF8Str)] public string Provider;
    }
    private sealed class ExtractorHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ExtractorHandle(IntPtr pointer) : base(true) => SetHandle(pointer);
        protected override bool ReleaseHandle() { Native.SherpaOnnxDestroySpeakerEmbeddingExtractor(handle); return true; }
    }
    private static class Native
    {
        private const string Library = "sherpa-onnx-c-api";
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SherpaOnnxCreateSpeakerEmbeddingExtractor(ref Utf8ExtractorConfig config);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void SherpaOnnxDestroySpeakerEmbeddingExtractor(IntPtr handle);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int SherpaOnnxSpeakerEmbeddingExtractorDim(ExtractorHandle handle);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SherpaOnnxSpeakerEmbeddingExtractorCreateStream(ExtractorHandle handle);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern int SherpaOnnxSpeakerEmbeddingExtractorIsReady(ExtractorHandle handle,IntPtr stream);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr SherpaOnnxSpeakerEmbeddingExtractorComputeEmbedding(ExtractorHandle handle,IntPtr stream);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)] internal static extern void SherpaOnnxSpeakerEmbeddingExtractorDestroyEmbedding(IntPtr embedding);
    }
}
