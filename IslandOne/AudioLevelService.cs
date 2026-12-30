using NAudio.CoreAudioApi;

namespace IslandOne;

/// <summary>
/// Audio meters and the microphone mute switch, through the same Windows interfaces the volume mixer uses.
/// Output peak drives the music waveform; microphone peak drives the call waveform.
/// Reading a meter does not open the microphone, so other apps (and Windows' mic indicator) are not affected.
/// </summary>
public sealed class AudioLevelService : IDisposable
{
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _output;
    private MMDevice? _mic;
    private DateTime _outputAt = DateTime.MinValue;
    private DateTime _micAt = DateTime.MinValue;
    private DateTime _outputRetryAt = DateTime.MinValue;
    private DateTime _micRetryAt = DateTime.MinValue;

    /// <summary>Speaker peak from 0 to 1, or -1 if it cannot be read.</summary>
    public float ReadOutputPeak()
    {
        try
        {
            var device = Get(ref _output, ref _outputAt, ref _outputRetryAt, DataFlow.Render, Role.Multimedia);
            return device?.AudioMeterInformation.MasterPeakValue ?? -1;
        }
        catch
        {
            _output = null;
            _outputRetryAt = DateTime.UtcNow.AddSeconds(5);
            return -1;
        }
    }

    /// <summary>Microphone peak from 0 to 1, or -1 if it cannot be read.</summary>
    public float ReadMicPeak()
    {
        try
        {
            var device = Get(ref _mic, ref _micAt, ref _micRetryAt, DataFlow.Capture, Role.Communications);
            return device?.AudioMeterInformation.MasterPeakValue ?? -1;
        }
        catch
        {
            _mic = null;
            _micRetryAt = DateTime.UtcNow.AddSeconds(5);
            return -1;
        }
    }

    /// <summary>Is the default communications microphone muted at system level? Null if unknown.</summary>
    public bool? IsMicMuted()
    {
        try
        {
            var device = Get(ref _mic, ref _micAt, ref _micRetryAt, DataFlow.Capture, Role.Communications);
            return device?.AudioEndpointVolume.Mute;
        }
        catch
        {
            _mic = null;
            _micRetryAt = DateTime.UtcNow.AddSeconds(5);
            return null;
        }
    }

    /// <summary>Mutes or unmutes the microphone for every app. Returns false if it did not work.</summary>
    public bool SetMicMuted(bool muted)
    {
        try
        {
            var device = Get(ref _mic, ref _micAt, ref _micRetryAt, DataFlow.Capture, Role.Communications);
            if (device == null) return false;
            device.AudioEndpointVolume.Mute = muted;
            return true;
        }
        catch
        {
            _mic = null;
            _micRetryAt = DateTime.UtcNow.AddSeconds(5);
            return false;
        }
    }

    // look the default device up again now and then, in case the user switches speakers, headset or mic
    private MMDevice? Get(ref MMDevice? device, ref DateTime stamp, ref DateTime retryAt, DataFlow flow, Role role)
    {
        if (device == null)
        {
            if (DateTime.UtcNow < retryAt) return null;
        }
        else if (DateTime.UtcNow - stamp <= TimeSpan.FromSeconds(15))
        {
            return device;
        }

        device?.Dispose();
        device = null;
        _enumerator ??= new MMDeviceEnumerator();
        device = _enumerator.GetDefaultAudioEndpoint(flow, role);
        stamp = DateTime.UtcNow;
        retryAt = DateTime.MinValue;
        return device;
    }

    public void Dispose()
    {
        try { _output?.Dispose(); } catch { }
        try { _mic?.Dispose(); } catch { }
        try { _enumerator?.Dispose(); } catch { }
        _output = _mic = null;
        _enumerator = null;
    }
}
