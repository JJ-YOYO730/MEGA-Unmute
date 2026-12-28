using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace MeetingAudioAgent.App.Capture;

internal readonly record struct EndpointPacket(byte[] Data, int Frames, long QpcTicks, bool Silent, bool Discontinuity, bool TimestampError);

internal interface ICaptureEndpoint : IDisposable
{
    string Id { get; }
    string Name { get; }
    WaveFormat Format { get; }
    bool IsMuted { get; }
    void Drain(Action<EndpointPacket> accept);
    void Stop();
}

internal interface ICaptureEndpoints
{
    IReadOnlyList<CaptureMicrophone> Microphones();
    string? DefaultId(CaptureChannel channel);
    ICaptureEndpoint Start(CaptureChannel channel, string? id);
}

// COM only marks the device list dirty. Device enumeration and WASAPI operations
// stay on the existing monitor and recorder threads respectively.
internal sealed class WindowsDeviceChanges : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _devices = new();
    private readonly Action _changed;

    internal WindowsDeviceChanges(Action changed)
    {
        _changed = changed;
        try { Marshal.ThrowExceptionForHR(_devices.RegisterEndpointNotificationCallback(this)); }
        catch { _devices.Dispose(); throw; }
    }

    public void OnDeviceAdded(string deviceId) => _changed();
    public void OnDeviceRemoved(string deviceId) => _changed();
    public void OnDeviceStateChanged(string deviceId, DeviceState state) => _changed();
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string deviceId) => _changed();
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }

    public void Dispose()
    {
        try { _devices.UnregisterEndpointNotificationCallback(this); }
        catch (COMException ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        finally { _devices.Dispose(); }
    }
}

// Uses the same WASAPI loopback and microphone endpoints as MeetingRecorder. Reading the
// capture service directly exposes the timestamp of the first frame in each native packet.
internal sealed class WindowsWasapiEndpoints : ICaptureEndpoints
{
    public IReadOnlyList<CaptureMicrophone> Microphones()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var defaultDevice = TryGetDefault(enumerator, CaptureChannel.Microphone);
        var list = new List<CaptureMicrophone>
            { new("", defaultDevice is null ? "系统默认麦克风" : $"系统默认 · {defaultDevice.FriendlyName}") };
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (device) list.Add(new(device.ID, device.FriendlyName));
        }
        return list;
    }

    public string? DefaultId(CaptureChannel channel)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = TryGetDefault(enumerator, channel);
        return device?.ID;
    }

    public ICaptureEndpoint Start(CaptureChannel channel, string? id)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = string.IsNullOrWhiteSpace(id) ? TryGetDefault(enumerator, channel) : enumerator.GetDevice(id);
        if (device is null) throw new IOException("未找到可用音频设备。");
        try { return new Endpoint(device, channel); }
        catch { device.Dispose(); throw; }
    }

    private static MMDevice? TryGetDefault(MMDeviceEnumerator enumerator, CaptureChannel channel)
    {
        var flow = channel == CaptureChannel.Microphone ? DataFlow.Capture : DataFlow.Render;
        var roles = channel == CaptureChannel.Microphone
            ? new[] { Role.Communications, Role.Console, Role.Multimedia }
            : new[] { Role.Console, Role.Multimedia, Role.Communications };
        foreach (var role in roles)
        {
            try { return enumerator.GetDefaultAudioEndpoint(flow, role); }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80070490)) { }
        }
        return null;
    }

    private sealed class Endpoint : ICaptureEndpoint
    {
        private readonly MMDevice _device;
        private readonly AudioClient _client;
        private readonly AudioCaptureClient _capture;
        private readonly bool _isMicrophone;
        private byte[] _buffer = [];
        private bool _running;

        public Endpoint(MMDevice device, CaptureChannel channel)
        {
            _device = device;
            _isMicrophone = channel == CaptureChannel.Microphone;
            Id = device.ID;
            Name = device.FriendlyName;
            _client = device.AudioClient;
            try
            {
                Format = _client.MixFormat;
                var flags = _isMicrophone ? AudioClientStreamFlags.None : AudioClientStreamFlags.Loopback;
                _client.Initialize(AudioClientShareMode.Shared, flags, TimeSpan.TicksPerMillisecond * 100, 0, Format, Guid.Empty);
                _capture = _client.AudioCaptureClient;
                _client.Start();
                _running = true;
            }
            catch { _client.Dispose(); throw; }
        }

        public string Id { get; }
        public string Name { get; }
        public WaveFormat Format { get; }
        public bool IsMuted => _isMicrophone && _device.AudioEndpointVolume.Mute;

        public void Drain(Action<EndpointPacket> accept)
        {
            for (var index = 0; index < 128 && _capture.GetNextPacketSize() > 0; index++)
            {
                var address = _capture.GetBuffer(out var frames, out var flags, out _, out var ticks);
                try
                {
                    if (frames <= 0) continue;
                    var silent = (flags & AudioClientBufferFlags.Silent) != 0;
                    if (!silent)
                    {
                        var count = checked(frames * Format.BlockAlign);
                        if (_buffer.Length < count) _buffer = new byte[count];
                        Marshal.Copy(address, _buffer, 0, count);
                    }
                    accept(new(_buffer, frames, ticks, silent,
                        (flags & AudioClientBufferFlags.DataDiscontinuity) != 0,
                        (flags & AudioClientBufferFlags.TimestampError) != 0));
                }
                finally { _capture.ReleaseBuffer(frames); }
            }
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;
            _client.Stop();
        }

        public void Dispose()
        {
            try { Stop(); }
            finally
            {
                try { _client.Dispose(); }
                finally { _device.Dispose(); }
            }
        }
    }
}
