namespace MeetingAudioAgent.Core.Audio;

public sealed record PcmWave(int SampleRate, int Channels, int BitsPerSample, byte[] Data)
{
    public long SampleCount => Data.LongLength / (Channels * BitsPerSample / 8);
}

internal readonly record struct PcmWaveHeader(int SampleRate, int Channels, long DataOffset, long SampleCount);

public static class WavePcm
{
    public static PcmWave Read(string path)
    {
        using var stream = File.OpenRead(path);
        var header = ReadHeader(stream);
        var length = header.SampleCount * header.Channels * 2;
        if (length > Array.MaxLength) throw new InvalidDataException("WAV 过大");
        stream.Position = header.DataOffset;
        var data = new byte[(int)length];
        stream.ReadExactly(data);
        return new(header.SampleRate, header.Channels, 16, data);
    }

    internal static PcmWaveHeader ReadHeader(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (stream.Length < 44 || !reader.ReadBytes(4).AsSpan().SequenceEqual("RIFF"u8))
            throw new InvalidDataException("不是 PCM WAV 文件");
        var limit = 8L + reader.ReadUInt32();
        if (limit > stream.Length || !reader.ReadBytes(4).AsSpan().SequenceEqual("WAVE"u8))
            throw new InvalidDataException("WAV 长度或标识无效");

        int sampleRate = 0, channels = 0, blockAlign = 0;
        long offset = 0, length = 0;
        while (stream.Position + 8 <= limit)
        {
            var id = reader.ReadBytes(4);
            var size = reader.ReadUInt32();
            var end = stream.Position + size;
            if (end > limit) throw new InvalidDataException("WAV 数据不完整");
            if (id.AsSpan().SequenceEqual("fmt "u8))
            {
                if (size < 16) throw new InvalidDataException("无效的 PCM 格式");
                var format = reader.ReadUInt16();
                channels = reader.ReadUInt16();
                sampleRate = reader.ReadInt32();
                _ = reader.ReadUInt32();
                blockAlign = reader.ReadUInt16();
                var bits = reader.ReadUInt16();
                if (format == 0xfffe && size >= 40 && reader.ReadUInt16() >= 22)
                {
                    var validBits = reader.ReadUInt16();
                    _ = reader.ReadUInt32(); // Channel mask.
                    var subformat = new Guid(reader.ReadBytes(16));
                    if (subformat == new Guid("00000001-0000-0010-8000-00aa00389b71") && validBits == 16) format = 1;
                }
                if (format != 1 || bits != 16 || blockAlign != channels * 2)
                    throw new InvalidDataException("仅接受 PCM16 WAV");
            }
            else if (id.AsSpan().SequenceEqual("data"u8))
            {
                offset = stream.Position;
                length = size;
            }
            stream.Position = end + size % 2;
        }
        if (sampleRate <= 0 || channels <= 0 || length == 0 || length % blockAlign != 0)
            throw new InvalidDataException("无有效 PCM 样本");
        return new(sampleRate, channels, offset, length / blockAlign);
    }
    public static void Write(string path, PcmWave wave)
    {
        if (wave.SampleRate <= 0 || wave.Channels <= 0 || wave.BitsPerSample != 16 || wave.Data.Length == 0 || wave.Data.Length % (wave.Channels * 2) != 0) throw new InvalidDataException("PCM 样本无效或为空");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = File.Create(path);
        WriteHeader(stream, wave.SampleRate, wave.Channels, wave.SampleCount);
        stream.Write(wave.Data);
    }
    internal static void WriteHeader(Stream stream, int sampleRate, int channels, long samples)
    {
        var length = checked((uint)(samples * channels * 2));
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8); writer.Write(checked(36u + length)); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((ushort)1); writer.Write((ushort)channels); writer.Write(sampleRate); writer.Write(sampleRate * channels * 2);
        writer.Write((ushort)(channels * 2)); writer.Write((ushort)16); writer.Write("data"u8); writer.Write(length);
    }
    public static IReadOnlyList<(long StartSample, long SampleCount, string Path)> Split(string path, string outputDirectory, int seconds = 240)
    {
        if (seconds < 1 || seconds > 240) throw new ArgumentOutOfRangeException(nameof(seconds)); var wave = Read(path);
        if (wave.Channels != 1 || wave.SampleRate != 16000) throw new InvalidDataException("处理副本须为 16kHz 单声道 PCM16");
        Directory.CreateDirectory(outputDirectory); var result = new List<(long, long, string)>(); var limit = (long)seconds * wave.SampleRate;
        for (long start = 0; start < wave.SampleCount; start += limit) { var count = Math.Min(limit, wave.SampleCount - start); var file = Path.Combine(outputDirectory, $"chunk-{result.Count:D5}.wav"); Write(file, new(wave.SampleRate, 1, 16, wave.Data.AsSpan(checked((int)(start * 2)), checked((int)(count * 2))).ToArray())); result.Add((start, count, file)); }
        return result;
    }
}
